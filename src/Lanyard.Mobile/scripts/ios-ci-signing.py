#!/usr/bin/env python3
"""Short-lived App Store signing for the iPhone release workflow (.github/workflows/mobile-ios.yml).

Xcode's automatic signing archives with a development profile, and Apple only issues those once a
device is registered to the account. This makes what an App Store upload actually needs, through
the App Store Connect API with the workflow's API key, and throws it away afterwards:

  create  - a new key pair and Apple Distribution certificate, written as a .p12, and an App Store
            provisioning profile for the app (replacing the previous run's). Prints the ids for revoke.
  revoke  - deletes that certificate and profile. Builds already uploaded aren't affected: the App
            Store re-signs them.

Environment: KEY_ID, ISSUER_ID, KEY_P8 (the .p8 contents), BUNDLE_ID, and for create OUT_DIR,
P12_PASSWORD. Needs only the `cryptography` package.
"""
import base64
import json
import os
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec, rsa
from cryptography.hazmat.primitives.asymmetric.utils import decode_dss_signature
from cryptography.hazmat.primitives.serialization import pkcs12
from cryptography.x509.oid import NameOID

API = "https://api.appstoreconnect.apple.com/v1"
PROFILE_NAME = "Lanyard CI App Store"


def b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def token() -> str:
    key = serialization.load_pem_private_key(os.environ["KEY_P8"].replace("\\n", "\n").encode(), password=None)
    header = {"alg": "ES256", "kid": os.environ["KEY_ID"], "typ": "JWT"}
    now = int(time.time())
    claims = {"iss": os.environ["ISSUER_ID"], "iat": now, "exp": now + 1200, "aud": "appstoreconnect-v1"}
    unsigned = f"{b64url(json.dumps(header).encode())}.{b64url(json.dumps(claims).encode())}"
    r, s = decode_dss_signature(key.sign(unsigned.encode(), ec.ECDSA(hashes.SHA256())))
    return f"{unsigned}.{b64url(r.to_bytes(32, 'big') + s.to_bytes(32, 'big'))}"


def call(method: str, path: str, body=None):
    request = urllib.request.Request(
        f"{API}{path}", method=method,
        data=json.dumps(body).encode() if body is not None else None,
        headers={"Authorization": f"Bearer {token()}", "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(request, timeout=60) as response:
            text = response.read().decode()
            return json.loads(text) if text else None
    except urllib.error.HTTPError as error:
        sys.exit(f"App Store Connect said {error.code} to {method} {path}: {error.read().decode()}")


def create() -> None:
    out = os.environ["OUT_DIR"]
    bundle_id = os.environ["BUNDLE_ID"]

    # The app's bundle id record (filter is a prefix match, so pick the exact one).
    bundles = call("GET", "/bundleIds?" + urllib.parse.urlencode({"filter[identifier]": bundle_id, "limit": 50}))["data"]
    bundle = next((b for b in bundles if b["attributes"]["identifier"] == bundle_id), None)
    if bundle is None:
        sys.exit(f"No app ID {bundle_id} in the developer account (Certificates, IDs & Profiles > Identifiers).")

    # A fresh key pair and certificate signing request; the private key never leaves this machine.
    key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    csr = (x509.CertificateSigningRequestBuilder()
           .subject_name(x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, "Lanyard CI")]))
           .sign(key, hashes.SHA256()))
    csr_pem = csr.public_bytes(serialization.Encoding.PEM).decode()

    cert = call("POST", "/certificates", {"data": {"type": "certificates", "attributes": {
        "certificateType": "DISTRIBUTION", "csrContent": csr_pem}}})["data"]
    cert_id = cert["id"]
    certificate = x509.load_der_x509_certificate(base64.b64decode(cert["attributes"]["certificateContent"]))

    with open(os.path.join(out, "distribution.p12"), "wb") as f:
        f.write(pkcs12.serialize_key_and_certificates(
            b"lanyard-ci", key, certificate, None,
            # The legacy algorithms: macOS's `security import` rejects the modern defaults
            # ("MAC verification failed").
            serialization.PrivateFormat.PKCS12.encryption_builder()
            .kdf_rounds(50000)
            .key_cert_algorithm(pkcs12.PBES.PBESv1SHA1And3KeyTripleDESCBC)
            .hmac_hash(hashes.SHA1())
            .build(os.environ["P12_PASSWORD"].encode())))

    # Replace the last run's profile (names must be unique), then make one with this certificate.
    existing = call("GET", "/profiles?" + urllib.parse.urlencode({"filter[name]": PROFILE_NAME, "limit": 50}))["data"]
    for profile in existing:
        call("DELETE", f"/profiles/{profile['id']}")

    profile = call("POST", "/profiles", {"data": {
        "type": "profiles",
        "attributes": {"name": PROFILE_NAME, "profileType": "IOS_APP_STORE"},
        "relationships": {
            "bundleId": {"data": {"type": "bundleIds", "id": bundle["id"]}},
            "certificates": {"data": [{"type": "certificates", "id": cert_id}]}}}})["data"]

    with open(os.path.join(out, "lanyard.mobileprovision"), "wb") as f:
        f.write(base64.b64decode(profile["attributes"]["profileContent"]))

    with open(os.path.join(out, "ids.json"), "w") as f:
        json.dump({"certificate": cert_id, "profile": profile["id"], "profileUuid": profile["attributes"]["uuid"],
                   "profileName": PROFILE_NAME}, f)

    print(f"Made certificate {cert_id} and profile '{PROFILE_NAME}' ({profile['attributes']['uuid']})")


def revoke() -> None:
    path = os.path.join(os.environ["OUT_DIR"], "ids.json")
    if not os.path.exists(path):
        print("Nothing to revoke.")
        return
    with open(path) as f:
        ids = json.load(f)
    call("DELETE", f"/profiles/{ids['profile']}")
    call("DELETE", f"/certificates/{ids['certificate']}")
    print(f"Revoked certificate {ids['certificate']} and deleted its profile.")


if __name__ == "__main__":
    {"create": create, "revoke": revoke}[sys.argv[1]]()
