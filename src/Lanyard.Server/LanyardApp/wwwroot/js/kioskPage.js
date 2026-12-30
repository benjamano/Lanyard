// kioskPage.js
// For KioskPageKeeper: tells the server when a kiosk's page is touched, and keeps the token in the
// page's address up to date without loading it again, so a reload weeks later still has one that works.
const SayUsedEveryMs = 30000;

let component = null;
let saidUsedAt = 0;

function used() {
    const now = Date.now();

    if (component && now - saidUsedAt >= SayUsedEveryMs) {
        saidUsedAt = now;
        component.invokeMethodAsync("Used").catch(() => { });
    }
}

export function start(ref) {
    component = ref;
    saidUsedAt = 0;
    document.addEventListener("pointerdown", used, true);
    document.addEventListener("keydown", used, true);
}

export function setToken(token) {
    const address = new URL(location.href);
    address.searchParams.set("token", token);

    // Straight to the browser, not through Blazor: it isn't a move to another page. The state is kept,
    // as Blazor has its own in there.
    history.replaceState(history.state, "", address);

    return true;
}

// After answering, so the server hears that it worked.
export function loadAgain() {
    setTimeout(() => location.reload(), 100);

    return true;
}

export function stop() {
    component = null;
    document.removeEventListener("pointerdown", used, true);
    document.removeEventListener("keydown", used, true);
}
