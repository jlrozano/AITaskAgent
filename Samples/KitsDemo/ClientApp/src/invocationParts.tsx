// Pieces shared by the Skills, Agents and Commands sub-tabs of the Configuration tab: the context each table gets from
// InvocationSettings (saving, errors, list updates) and the small cells and controls they all draw.
import type { ReactNode } from "react";
import type { I18n } from "./i18n/react.tsx";
import type { Key, Translate } from "./i18n/index.ts";
import type { AgentItem, CommandItem, InvocationKind, SkillItem } from "./invocation.ts";

export type ItemOf = { skills: SkillItem; agents: AgentItem; commands: CommandItem };
export type Item = ItemOf[InvocationKind];

export interface Ctx {
  t: Translate;
  rich: I18n["rich"];
  busy: (kind: InvocationKind, name: string) => boolean;
  error: (kind: InvocationKind, name: string) => string | undefined;
  setError: (kind: InvocationKind, name: string, message: string | null) => void;
  mark: (kind: InvocationKind, name: string, on: boolean) => void;
  /** Saves `patch` (optimistic) with a PUT of `body`; the server's item replaces the one in the list. */
  save: <K extends InvocationKind>(kind: K, name: string, patch: Partial<ItemOf[K]>, body: object) => Promise<boolean>;
  restore: (kind: InvocationKind, name: string) => void;
  /** Changes a list in place (after a create, rename, delete or duplicate of a skill, or a restore of an agent). */
  update: <K extends InvocationKind>(kind: K, fn: (list: ItemOf[K][]) => ItemOf[K][]) => void;
}

export function Switch({ checked, disabled, label, title, onChange }: { checked: boolean; disabled: boolean; label: string; title?: string; onChange: (on: boolean) => void }) {
  return (
    <label className="kd-switch" title={title ?? label}>
      <input type="checkbox" role="switch" checked={checked} disabled={disabled} aria-label={label} onChange={(e) => onChange(e.target.checked)} />
      <span className="kd-switch__track" aria-hidden="true" />
    </label>
  );
}

export function Head({ label, hint }: { label: string; hint?: string }) {
  return <th scope="col" title={hint}>{hint ? <span className="kd-inv__hinted">{label}</span> : label}</th>;
}

export function Name({ name, usage }: { name: string; usage: string | null }) {
  return (
    <td className="kd-inv__name">
      <code>/{name}</code>
      {usage && usage !== `/${name}` && <div className="kd-inv__usage kd-muted"><code>{usage}</code></div>}
    </td>
  );
}

/** The marker and the restore button of a built-in item's flags (the button only when an override exists), plus `extra`. */
export function Tail({ ctx, kind, item, restorable, extra }: { ctx: Ctx; kind: InvocationKind; item: Item; restorable: boolean; extra?: ReactNode }) {
  const { t } = ctx;
  return (
    <td className="kd-inv__tail">
      {restorable && item.overridden && (
        <>
          <span className="kd-chip" title={t("inv.overridden.title")}>{t("inv.overridden")}</span>
          <button type="button" className="kd-inv__btn" disabled={ctx.busy(kind, item.name)} onClick={() => ctx.restore(kind, item.name)}>{t("inv.restore")}</button>
        </>
      )}
      {extra}
    </td>
  );
}

export function RowError({ ctx, kind, name, cols }: { ctx: Ctx; kind: InvocationKind; name: string; cols: number }) {
  const message = ctx.error(kind, name);
  return message ? (
    <tr className="kd-inv__errrow"><td colSpan={cols} role="alert">/{name}: {message}</td></tr>
  ) : null;
}

/** A full-width row under an item: its viewer or editor. */
export function DetailRow({ cols, label, children }: { cols: number; label: string; children: ReactNode }) {
  return (
    <tr className="kd-inv__detailrow">
      <td colSpan={cols}>
        <section className="kd-inv__detail" aria-label={label}>{children}</section>
      </td>
    </tr>
  );
}

/** A read-only block of Markdown or prompt text, monospace, keeping its line breaks. */
export function TextBlock({ text, label }: { text: string; label: string }) {
  return <pre className="kd-inv__text" aria-label={label} tabIndex={0}>{text}</pre>;
}

export const toggleLabel = (t: Translate, key: Key, name: string) => `${t(key)}: /${name}`;
