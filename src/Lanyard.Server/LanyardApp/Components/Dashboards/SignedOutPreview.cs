namespace Lanyard.App.Components.Dashboards;

// Cascaded by the designer's TV preview, so widgets that show less on a kiosk show the same there,
// whoever is previewing. BeforeSignIn: as a kiosk staff sign in on, before anybody has, where names
// never show. Absent everywhere else.
public sealed record SignedOutPreview(bool BeforeSignIn = false);
