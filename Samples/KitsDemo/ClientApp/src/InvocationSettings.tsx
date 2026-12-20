// The Configuration tab: sub-tabs "Models" (the llm-config kit, passed in), "Skills", "Agents" and "Commands". The last three
// read GET /api/invocation: who can invoke what (the `/` menu for the user, the tools and the skill list for the model, the
// coordinator's commands), the content of the user skills (SkillsPanel) and the instructions of every agent (AgentsPanel).
// A toggle saves on change (optimistic, rolled back with the server's message if it fails).
import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import { getJson } from "./api.ts";
import { useT } from "./i18n/react.tsx";
import { applyItem, patchItem, type CommandItem, type InvocationKind, type InvocationList } from "./invocation.ts";
import { itemUrl, send, type SaveResult } from "./invocationApi.ts";
import { Head, Name, RowError, Switch, Tail, toggleLabel, type Ctx, type ItemOf } from "./invocationParts.tsx";
import { SkillsPanel } from "./SkillsPanel.tsx";
import { AgentsPanel } from "./AgentsPanel.tsx";

type Sub = "models" | InvocationKind;
const SUBS: readonly Sub[] = ["models", "skills", "agents", "commands"];

function initialSub(): Sub {
  const s = new URLSearchParams(window.location.search).get("sub");
  return SUBS.find((x) => x === s) ?? "models";
}

/** Keeps `?sub=` in the address (without a history entry) so a reload or a shared link opens the same sub-tab. */
function rememberSub(sub: Sub) {
  const url = new URL(window.location.href);
  if (sub === "models") url.searchParams.delete("sub");
  else url.searchParams.set("sub", sub);
  window.history.replaceState(null, "", url);
}

export function InvocationSettings({ models, active }: { models: ReactNode; active: boolean }) {
  const { t, rich, lang } = useT();
  const [sub, setSub] = useState<Sub>(initialSub);
  const [data, setData] = useState<InvocationList | null>(null);
  const [status, setStatus] = useState<"loading" | "ready" | "error">("loading");
  const [saving, setSaving] = useState<ReadonlySet<string>>(new Set());
  const [errors, setErrors] = useState<Readonly<Record<string, string>>>({});
  const [focusAgent, setFocusAgent] = useState<string | null>(null);
  const request = useRef(0);
  const dataRef = useRef<InvocationList | null>(null);
  dataRef.current = data;

  const load = useCallback(async () => {
    const mine = ++request.current;
    setStatus("loading");
    const list = await getJson<InvocationList>("/api/invocation");
    if (mine !== request.current) return;
    if (list) {
      setData(list);
      setErrors({});
    }
    setStatus(list ? "ready" : "error");
  }, []);

  // Descriptions are localized by the server, and the lists may have changed elsewhere: reload on each visit and language change.
  useEffect(() => {
    if (active && sub !== "models") void load();
  }, [active, sub, lang, load]);

  const choose = (s: Sub) => {
    setSub(s);
    rememberSub(s);
  };
  const onFocused = useCallback(() => setFocusAgent(null), []);

  const key = (kind: InvocationKind, name: string) => `${kind}:${name}`;
  const setError = (k: string, message: string | null) =>
    setErrors((e) => {
      const { [k]: _gone, ...rest } = e;
      return message ? { ...rest, [k]: message } : rest;
    });
  const mark = (k: string, on: boolean) =>
    setSaving((s) => {
      const n = new Set(s);
      if (on) n.add(k);
      else n.delete(k);
      return n;
    });
  const replaceIn = <K extends InvocationKind>(kind: K, fn: (list: ItemOf[K][]) => ItemOf[K][]) =>
    setData((d) => (d ? ({ ...d, [kind]: fn(d[kind] as ItemOf[K][]) } as InvocationList) : d));

  const run = async <K extends InvocationKind>(kind: K, name: string, patch: Partial<ItemOf[K]> | null, call: () => Promise<SaveResult<ItemOf[K]>>) => {
    const k = key(kind, name);
    const before = (dataRef.current?.[kind] as ItemOf[K][] | undefined)?.find((x) => x.name === name);
    mark(k, true);
    setError(k, null);
    if (patch) replaceIn(kind, (l) => patchItem(l, name, patch));
    const r = await call();
    mark(k, false);
    if (r.ok) {
      replaceIn(kind, (l) => applyItem(l, r.item));
      return true;
    }
    if (before) replaceIn(kind, (l) => applyItem(l, before));
    setError(k, r.message ?? t("inv.error.save"));
    return false;
  };

  const ctx: Ctx = {
    t,
    rich,
    busy: (kind, name) => saving.has(key(kind, name)),
    error: (kind, name) => errors[key(kind, name)],
    setError: (kind, name, message) => setError(key(kind, name), message),
    mark: (kind, name, on) => mark(key(kind, name), on),
    save: (kind, name, patch, body) => run(kind, name, patch, () => send(`PUT`, itemUrl(kind, name), body)),
    restore: (kind, name) => void run(kind, name, null, () => send("DELETE", itemUrl(kind, name))),
    update: replaceIn,
  };

  return (
    <div className="kd-inv">
      <nav className="kd-subtabs" role="tablist" aria-label={t("inv.sub.aria")}>
        {SUBS.map((s) => (
          <button key={s} type="button" role="tab" aria-selected={sub === s} onClick={() => choose(s)}>{t(`inv.sub.${s}`)}</button>
        ))}
      </nav>
      {/* The editor of the models stays mounted (hidden) so an edit in progress survives a visit to another sub-tab. */}
      <div hidden={sub !== "models"}>{models}</div>
      {sub !== "models" && (
        <div className="kd-inv__body" role="tabpanel">
          <p className="kd-inv__hint kd-muted">{t("inv.hint.newFlows")}</p>
          {status === "error" ? (
            <div className="kd-inv__state" role="alert">
              <span>{t("inv.error.load")}</span>
              <button type="button" className="kd-inv__btn" onClick={() => void load()}>{t("inv.retry")}</button>
            </div>
          ) : !data ? (
            <p className="kd-inv__state kd-muted" role="status">{t("inv.loading")}</p>
          ) : (
            <div aria-busy={status === "loading"}>
              {sub === "skills" && <SkillsPanel items={data.skills} ctx={ctx} />}
              {sub === "agents" && (
                <AgentsPanel items={data.agents} profiles={data.profiles} tools={data.tools ?? []} skills={data.skills} ctx={ctx}
                  focus={focusAgent} onFocused={onFocused} />
              )}
              {sub === "commands" && (
                <CommandsTable items={data.commands} ctx={ctx} onOpenAgent={(name) => { setFocusAgent(name); choose("agents"); }} />
              )}
            </div>
          )}
        </div>
      )}
    </div>
  );
}

// ------------------------------------------------------------------ commands

function CommandsTable({ items, ctx, onOpenAgent }: { items: CommandItem[]; ctx: Ctx; onOpenAgent: (agent: string) => void }) {
  const { t } = ctx;
  if (items.length === 0) return <p className="kd-inv__state kd-muted">{t("inv.empty.commands")}</p>;
  return (
    <>
      <p className="kd-muted kd-inv__intro">{t("commands.intro")}</p>
      <table className="kd-inv__table">
        <thead>
          <tr>
            <Head label={t("inv.col.name")} />
            <Head label={t("inv.col.description")} />
            <Head label={t("commands.col.runs")} hint={t("commands.runs.hint")} />
            <Head label={t("inv.col.origin")} />
            <Head label={t("inv.col.enabled")} hint={t("inv.enabled.hint")} />
            <Head label={t("inv.col.state")} />
          </tr>
        </thead>
        <tbody>
          {items.flatMap((c) => [
            <tr key={c.name}>
              <Name name={c.name} usage={c.usage} />
              <td>{c.description}</td>
              <td>
                {c.runs === "agent" && c.agent ? (
                  <span className="kd-inv__runs">
                    <span className="kd-chip" data-kind="agent">{t("commands.runs.agent", { agent: c.agent })}</span>
                    <button type="button" className="kd-link" onClick={() => onOpenAgent(c.agent!)}>{t("commands.openAgent", { agent: c.agent })}</button>
                  </span>
                ) : (
                  <span className="kd-chip" title={t(c.runs === "host" ? "commands.runs.host.title" : "commands.runs.deterministic.title")}>
                    {t(c.runs === "host" ? "commands.runs.host" : "commands.runs.deterministic")}
                  </span>
                )}
              </td>
              <td><span className="kd-origin">{c.runs === "host" ? t("commands.origin.host") : t("inv.origin.coordinator")}</span></td>
              <td><Switch checked={c.enabled} disabled={ctx.busy("commands", c.name)} label={toggleLabel(t, "inv.col.enabled", c.name)} onChange={(on) => void ctx.save("commands", c.name, { enabled: on }, { enabled: on })} /></td>
              <Tail ctx={ctx} kind="commands" item={c} restorable />
            </tr>,
            <RowError key={`${c.name}!`} ctx={ctx} kind="commands" name={c.name} cols={6} />,
          ])}
        </tbody>
      </table>
    </>
  );
}
