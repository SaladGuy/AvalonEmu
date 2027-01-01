import { defaultServerUrl, STORAGE_KEY } from "./config";
import { DEMO } from "./demo";
import type { Overview } from "./types";

export function savedServerUrl(): string {
  try {
    return localStorage.getItem(STORAGE_KEY)?.trim() || defaultServerUrl();
  } catch {
    return defaultServerUrl();
  }
}

export function saveServerUrl(url: string): void {
  localStorage.setItem(STORAGE_KEY, url.replace(/\/+$/, ""));
}

export async function loadOverview(base: string): Promise<{ data: Overview; demo: boolean }> {
  const root = base.replace(/\/+$/, "");
  const controller = new AbortController();
  const timer = window.setTimeout(() => controller.abort(), 3500);
  try {
    const response = await fetch(`${root}/api/dashboard/overview`, {
      signal: controller.signal,
      headers: { Accept: "application/json" },
    });
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
    const data = (await response.json()) as Overview;
    if (!data?.status || !data.characters) throw new Error("unexpected payload");
    return { data, demo: false };
  } catch {
    return { data: DEMO, demo: true };
  } finally {
    window.clearTimeout(timer);
  }
}
