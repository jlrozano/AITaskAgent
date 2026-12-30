// The files of `create_download` (server: Tools/Downloads.cs and FileEndpoints.cs): a card in the thread and the «Ficheros»
// list of the side panel, in both tabs. Every file belongs to one session: the agents tab's sid, or `chat:<id>` in the chat
// tab. The server answers 404 to a request without the file's own session, so every link to /api/files carries `?sid=`.
import { createContext, useCallback, useContext, useEffect, useState, type RefObject } from "react";
import type { NoticePart, RendererProps } from "@jlrozano/aitaskagent-chat";
import { parseCard, type FileCard } from "./agentFlow.ts";
import { IconTrash } from "./icons.tsx";
import { formatSize } from "./i18n/index.ts";
import { useT } from "./i18n/react.tsx";
import { apiFetch } from "./api.ts";

/** GET /api/files?sid=: the files of a session, newest first. */
export interface SessionFile { id: string; name: string; size: number; createdAt: string; url: string }

/** A size in the language of the page (B, KB, MB). */
export const fileSize = (bytes: number): string => formatSize(bytes);

const FILES_PATH = "/api/files/";

/** `url` with the session the server checks; anything that is not a link to /api/files is left as it is. */
export function withSession(url: string, sid: string): string {
  try {
    const u = new URL(url, window.location.origin);
    if (u.origin !== window.location.origin || !u.pathname.startsWith(FILES_PATH)) return url;
    u.searchParams.set("sid", sid);
    return u.pathname + u.search;
  } catch {
    return url;
  }
}

/**
 * The model writes the link as the tool returned it (`/api/files/{id}/{name}`): before the browser follows one inside `root`
 * (click, middle click, context menu for «copy link» or «open in a new tab»), it gets the session of this tab.
 */
export function useSessionFileLinks(root: RefObject<HTMLElement | null>, sid: string) {
  useEffect(() => {
    const el = root.current;
    if (!el) return undefined;
    const fix = (e: Event) => {
      const a = (e.target as HTMLElement | null)?.closest?.("a[href]") as HTMLAnchorElement | null;
      if (!a || !el.contains(a)) return;
      const href = a.getAttribute("href") ?? "";
      const next = withSession(href, sid);
      if (next !== href) {
        a.setAttribute("href", next);
        // A download, not a navigation: the server always answers as an attachment.
        a.setAttribute("download", "");
      }
    };
    const events = ["click", "auxclick", "contextmenu", "focusin"] as const;
    for (const type of events) el.addEventListener(type, fix, true);
    return () => {
      for (const type of events) el.removeEventListener(type, fix, true);
    };
  }, [root, sid]);
}

export interface SessionFiles {
  sid: string;
  /** null until the first answer (or when the server cannot be reached). */
  files: SessionFile[] | null;
  refresh: () => void;
  remove: (id: string) => Promise<void>;
}

/** The files of `sid`, fetched again whenever `version` changes (a new `create_download` in the thread). */
export function useSessionFiles(sid: string, version: number): SessionFiles {
  const [files, setFiles] = useState<SessionFile[] | null>(null);
  const [tick, setTick] = useState(0);
  const refresh = useCallback(() => setTick((t) => t + 1), []);
  useEffect(() => {
    let live = true;
    void apiFetch(`/api/files?sid=${encodeURIComponent(sid)}`)
      .then((r) => (r.ok ? (r.json() as Promise<{ files: SessionFile[] }>) : null))
      .then((body) => live && setFiles(body?.files ?? null))
      .catch(() => live && setFiles(null));
    return () => {
      live = false;
    };
  }, [sid, version, tick]);
  const remove = useCallback(
    async (id: string) => {
      setFiles((f) => f?.filter((x) => x.id !== id) ?? f);
      await apiFetch(`/api/files/${encodeURIComponent(id)}?sid=${encodeURIComponent(sid)}`, { method: "DELETE" }).catch(() => undefined);
      refresh();
    },
    [sid, refresh],
  );
  return { sid, files, refresh, remove };
}

/** Removes every file of a session (a new session leaves the old one behind). */
export function deleteSessionFiles(sid: string): void {
  void apiFetch(`/api/files?sid=${encodeURIComponent(sid)}`, { method: "DELETE" }).catch(() => undefined);
}

export const FilesContext = createContext<SessionFiles | null>(null);

/** The card of a file in the thread: its name, size and the download button (or that it is gone). */
export function FileNotice({ part }: RendererProps<NoticePart>) {
  const card = parseCard<FileCard>(part.message);
  const ctx = useContext(FilesContext);
  const { t } = useT();
  if (!card || !ctx) return null;
  const gone = ctx.files !== null && !ctx.files.some((f) => f.id === card.fileId);
  return (
    <div className="kd-cmd kd-file" data-status={gone ? "gone" : "ready"} role="group" aria-label={t("files.card.aria", { name: card.name })}>
      <p className="kd-cmd__head">
        <span className="kd-cmd__label">{t("files.card.label")}</span> <strong className="kd-file__name" title={card.name}>{card.name}</strong>
        <span className="kd-file__size">{fileSize(card.size)}</span>
        {card.processId ? <code className="kd-file__by" title={t("files.card.by")}>{card.processId}</code> : null}
        {gone ? (
          <span className="kd-muted kd-file__gone">{t("files.card.gone")}</span>
        ) : (
          <a className="kd-file__download" href={withSession(card.url, ctx.sid)} download={card.name}>{t("files.download")}</a>
        )}
      </p>
    </div>
  );
}

/** «Ficheros» of the side panel: the files of the session with their download link and a delete button. */
export function FilesList({ files }: { files: SessionFiles }) {
  const { t } = useT();
  const list = files.files ?? [];
  return (
    <section aria-label={t("files.title")} className="kd-files">
      <h3>{t("files.heading", { count: list.length })}</h3>
      {list.length === 0 ? (
        <p className="kd-flow__note">{t("files.empty")}</p>
      ) : (
        <ul className="kd-files__list">
          {list.map((f) => (
            <li key={f.id} className="kd-files__item">
              <a href={withSession(f.url, files.sid)} download={f.name} className="kd-files__name" title={t("files.downloadName", { name: f.name })}>{f.name}</a>
              <span className="kd-files__size">{fileSize(f.size)}</span>
              <button type="button" className="kd-files__delete" title={t("files.delete", { name: f.name })} aria-label={t("files.delete", { name: f.name })} onClick={() => void files.remove(f.id)}>
                <IconTrash />
              </button>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
