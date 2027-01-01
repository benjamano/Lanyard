using System.Buffers.Binary;
using Lanyard.Application.Services.Common;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Common;

[TestClass]
public class QrCodeDataUriTests
{
    // The kiosk's page sizes the code from this count, so a wrong one would draw uneven squares.
    [TestMethod]
    [DataRow("http://localhost:5096/kiosk-sign-in/")]
    [DataRow("https://a-much-longer-address.lanyard.example/kiosk-sign-in/")]
    public void CreateForScreen_SaysHowManySquaresThePictureHasAcross(string address)
    {
        (string uri, int squares) = QrCodeDataUri.CreateForScreen(address + new string('a', 43));

        // A PNG gives its width 16 bytes in, and each square is drawn 8 wide.
        byte[] png = Convert.FromBase64String(uri.Split(',')[1]);
        Assert.AreEqual(squares * 8, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
    }
}
