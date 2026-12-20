// The calls of the invocation endpoints (PUT, POST and DELETE answer the updated item or its detail).
import { apiFetch } from "./api.ts";
import type { InvocationKind } from "./invocation.ts";

export type SaveResult<T> = { ok: true; item: T } | { ok: false; message: string | null };

/** Calls an endpoint that answers JSON; on a non-2xx, the `message` of its `{ code, message }` body (null if none). */
export async function send<T>(method: "PUT" | "POST" | "DELETE", url: string, body?: unknown): Promise<SaveResult<T>> {
  try {
    const init: RequestInit = { method };
    if (body !== undefined) {
      init.headers = { "Content-Type": "application/json" };
      init.body = JSON.stringify(body);
    }
    const r = await apiFetch(url, init);
    if (r.ok) return { ok: true, item: (await r.json()) as T };
    let message: string | null = null;
    try {
      const e = (await r.json()) as { message?: unknown };
      if (typeof e.message === "string" && e.message) message = e.message;
    } catch {
      /* not a JSON error: the caller shows its generic text */
    }
    return { ok: false, message };
  } catch {
    return { ok: false, message: null };
  }
}

export const itemUrl = (kind: InvocationKind, name: string) => `/api/invocation/${kind}/${encodeURIComponent(name)}`;
/** The content of a user skill (PUT, DELETE) or of an agent's instructions override (DELETE). */
export const contentUrl = (kind: "skills" | "agents", name: string) => `${itemUrl(kind, name)}/content`;
export const duplicateUrl = (name: string) => `${itemUrl("skills", name)}/duplicate`;
export const SKILLS_URL = "/api/invocation/skills";
export const PROMPTS_URL = "/api/invocation/prompts";
