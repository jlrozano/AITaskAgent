// Every request to the demo's server says the language of the page in `Accept-Language` ("en" or "es"): the server writes
// its own texts in it (errors, command descriptions, the simulated mode's scripts, the plan's options).
import { getLang, onLangChange } from "./i18n/index.ts";

/**
 * Headers for the kits' clients (`ChatClient`, the llm-config client): they spread them on every request, so this one
 * object, kept up to date with the language, is enough.
 */
export const languageHeaders: Record<string, string> = { "Accept-Language": getLang() };
onLangChange((lang) => {
  languageHeaders["Accept-Language"] = lang;
});

/** `fetch` with the language of the page. */
export function apiFetch(input: string, init: RequestInit = {}): Promise<Response> {
  const headers = new Headers(init.headers);
  headers.set("Accept-Language", getLang());
  return fetch(input, { ...init, headers });
}

/** GET of a JSON body; null on any failure. */
export async function getJson<T>(url: string): Promise<T | null> {
  try {
    const r = await apiFetch(url);
    return r.ok ? ((await r.json()) as T) : null;
  } catch {
    return null;
  }
}
