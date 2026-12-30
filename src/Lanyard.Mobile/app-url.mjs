// The site the app opens. LANYARD_APP_URL points a build at another server, e.g. a dev machine on
// the LAN: LANYARD_APP_URL=http://192.168.0.10:5197 npm run sync
export const serverUrl = (process.env.LANYARD_APP_URL ?? 'https://lanyard.benjaminmercer.co.uk').replace(/\/$/, '');
