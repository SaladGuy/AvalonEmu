/** Display name. Change this one constant to rebrand the dashboard. */
export const BRAND = "AvalonEmu";

export const STORAGE_KEY = "avalonemu.dashboard.serverUrl";
export const REFRESH_MS = 12_000;
export const DEFAULT_REMOTE_URL = "http://127.0.0.1:8080";

/** Same-origin when the game server itself hosts /dashboard; otherwise the local panel. */
export function defaultServerUrl(): string {
  if (typeof location !== "undefined" && location.pathname.startsWith("/dashboard")) {
    return location.origin;
  }
  return DEFAULT_REMOTE_URL;
}
