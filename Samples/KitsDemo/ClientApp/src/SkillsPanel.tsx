// Configuration → Skills: the shipped skills (read only, «Duplicate to edit») and the user's own (App_Data/skills: create,
// edit the frontmatter and the Markdown body, rename, delete; a copy of a shipped skill is «customized» and deleting it
// restores the original). Every save goes through the server, which parses the SKILL.md with the framework's parser first.
import { useEffect, useMemo, useState } from "react";
import { renderMarkdown } from "@jlrozano/aitaskagent-chat";
import { getJson } from "./api.ts";
import {
  disableChoice, disableValue, emptySkillFile, nobodyCanUse, replaceItem, skillDraftProblems, skillFileChanged, skillFileNobodyCanUse, skillPayload,
  type DisableChoice, type SkillDetail, type SkillFile, type SkillItem,
} from "./invocation.ts";
import { SKILLS_URL, contentUrl, duplicateUrl, itemUrl, send } from "./invocationApi.ts";
import { DetailRow, Head, Name, RowError, Switch, Tail, TextBlock, toggleLabel, type Ctx } from "./invocationParts.tsx";

const COLS = 7;
const NEW = "\u0000new";

export function SkillsPanel({ items, ctx }: { items: SkillItem[]; ctx: Ctx }) {
  const { t } = ctx;
  const [open, setOpen] = useState<string | null>(null);

  const replaced = (oldName: string, item: SkillItem | null, keepOpen: boolean) => {
    ctx.update("skills", (l) => replaceItem(l, oldName, item));
    setOpen(keepOpen && item ? item.name : null);
  };

  return (
    <div className="kd-inv__panel">
      <div className="kd-inv__toolbar">
        <p className="kd-muted">{t("skills.intro")}</p>
        <button type="button" className="kd-inv__btn kd-inv__btn--primary" disabled={open === NEW} onClick={() => setOpen(NEW)}>{t("skills.new")}</button>
      </div>
      {open === NEW && (
        <section className="kd-inv__detail kd-inv__detail--new" aria-label={t("skills.new")}>
          <h3 className="kd-inv__detailtitle">{t("skills.new")}</h3>
          <SkillEditor ctx={ctx} initial={emptySkillFile()} detail={null} onCancel={() => setOpen(null)}
            onSaved={(d) => replaced(d.name, d, true)} onDeleted={() => setOpen(null)} />
        </section>
      )}
      {items.length === 0 ? (
        <p className="kd-inv__state kd-muted">{t("inv.empty.skills")}</p>
      ) : (
        <table className="kd-inv__table">
          <thead>
            <tr>
              <Head label={t("inv.col.name")} />
              <Head label={t("inv.col.description")} />
              <Head label={t("inv.col.origin")} />
              <Head label={t("inv.col.menu")} hint={t("inv.menu.hint")} />
              <Head label={t("inv.col.model")} hint={t("inv.model.skill.hint")} />
              <Head label={t("inv.col.state")} />
              <Head label={t("inv.col.content")} />
            </tr>
          </thead>
          <tbody>
            {items.flatMap((s) => {
              const busy = ctx.busy("skills", s.name);
              const isOpen = open === s.name;
              return [
                <tr key={s.name} className={isOpen ? "kd-inv__row--open" : undefined}>
                  <Name name={s.name} usage={s.usage} />
                  <td>
                    <div>{s.description}</div>
                    {nobodyCanUse(s) && <div className="kd-inv__invalid" role="note">{t("inv.warn.nobody")}</div>}
                  </td>
                  <td><SkillOrigin item={s} ctx={ctx} /></td>
                  <td><Switch checked={s.userInvocable} disabled={busy} label={toggleLabel(t, "inv.col.menu", s.name)} onChange={(on) => void ctx.save("skills", s.name, { userInvocable: on }, { userInvocable: on })} /></td>
                  <td><Switch checked={s.modelInvocable} disabled={busy} label={toggleLabel(t, "inv.col.model", s.name)} onChange={(on) => void ctx.save("skills", s.name, { modelInvocable: on }, { modelInvocable: on })} /></td>
                  <Tail ctx={ctx} kind="skills" item={s} restorable />
                  <td className="kd-inv__tail">
                    <button type="button" className="kd-inv__btn" aria-expanded={isOpen} onClick={() => setOpen(isOpen ? null : s.name)}>
                      {isOpen ? t("inv.close") : s.editable ? t("inv.edit") : t("inv.view")}
                    </button>
                  </td>
                </tr>,
                <RowError key={`${s.name}!`} ctx={ctx} kind="skills" name={s.name} cols={COLS} />,
                isOpen ? (
                  <DetailRow key={`${s.name}#`} cols={COLS} label={t("skills.detail", { name: s.name })}>
                    <SkillDetailView key={`${s.name}:${s.origin}`} name={s.name} ctx={ctx} onClose={() => setOpen(null)}
                      onReplaced={(oldName, item, keepOpen) => replaced(oldName, item, keepOpen)} />
                  </DetailRow>
                ) : null,
              ];
            })}
          </tbody>
        </table>
      )}
    </div>
  );
}

function SkillOrigin({ item, ctx }: { item: SkillItem; ctx: Ctx }) {
  const { t } = ctx;
  if (item.origin === "builtin") return <span className="kd-origin">{t("inv.origin.builtin")}</span>;
  return item.customized ? (
    <span className="kd-origin" data-origin="user" title={t("skills.customized.title")}>{t("skills.origin.customized")}</span>
  ) : (
    <span className="kd-origin" data-origin="user" title={t("skills.user.title")}>{t("skills.origin.user")}</span>
  );
}

/** Loads the detail of a skill and shows its editor (a user skill) or its read-only view (a shipped one). */
function SkillDetailView({ name, ctx, onClose, onReplaced }: {
  name: string; ctx: Ctx; onClose: () => void; onReplaced: (oldName: string, item: SkillItem | null, keepOpen: boolean) => void;
}) {
  const { t } = ctx;
  const [detail, setDetail] = useState<SkillDetail | null | "error">(null);
  const [duplicating, setDuplicating] = useState(false);
  const [message, setMessage] = useState<string | null>(null);

  useEffect(() => {
    let live = true;
    void getJson<SkillDetail>(itemUrl("skills", name)).then((d) => live && setDetail(d ?? "error"));
    return () => { live = false; };
  }, [name]);

  if (detail === null) return <p className="kd-muted" role="status">{t("inv.loading")}</p>;
  if (detail === "error") return <p role="alert">{t("skills.error.load")}</p>;

  if (detail.editable) {
    return <SkillEditor ctx={ctx} initial={detail.file} detail={detail} onCancel={onClose}
      onSaved={(d, oldName) => { setDetail(d); onReplaced(oldName ?? d.name, d, true); }} onDeleted={(item) => onReplaced(name, item, false)} />;
  }

  const duplicate = async () => {
    setDuplicating(true);
    setMessage(null);
    const r = await send<SkillDetail>("POST", duplicateUrl(name));
    setDuplicating(false);
    if (r.ok) onReplaced(name, r.item, true);
    else setMessage(r.message ?? t("inv.error.save"));
  };

  return (
    <div className="kd-skill">
      <p className="kd-inv__note kd-muted">{t("skills.builtin.note")}</p>
      <SkillReadOnly file={detail.file} ctx={ctx} />
      <Resources detail={detail} ctx={ctx} />
      {message && <p className="kd-inv__invalid" role="alert">{message}</p>}
      <div className="kd-inv__actions">
        <button type="button" className="kd-inv__btn kd-inv__btn--primary" disabled={duplicating} onClick={() => void duplicate()}>{t("skills.duplicate")}</button>
        <button type="button" className="kd-inv__btn" onClick={onClose}>{t("inv.close")}</button>
      </div>
    </div>
  );
}

function SkillReadOnly({ file, ctx }: { file: SkillFile; ctx: Ctx }) {
  const { t } = ctx;
  return (
    <>
      <dl className="kd-inv__fields">
        <dt>{t("skills.field.description")}</dt><dd>{file.description}</dd>
        <dt>{t("skills.field.argumentHint")}</dt><dd>{file.argumentHint ? <code>{file.argumentHint}</code> : <span className="kd-muted">{t("skills.none")}</span>}</dd>
        <dt>{t("skills.field.userInvocable")}</dt><dd><code>{String(file.userInvocable)}</code></dd>
        <dt>{t("skills.field.disable")}</dt><dd><code>{file.disableModelInvocation === null ? t("skills.disable.explicitShort") : String(file.disableModelInvocation)}</code></dd>
      </dl>
      <TextBlock text={file.body} label={t("skills.field.body")} />
    </>
  );
}

function Resources({ detail, ctx }: { detail: SkillDetail; ctx: Ctx }) {
  const { t } = ctx;
  return (
    <div className="kd-inv__resources">
      <span className="kd-muted">{t("skills.resources")}</span>{" "}
      {detail.resources.length === 0 ? <span className="kd-muted">{t("skills.none")}</span> : (
        <ul>{detail.resources.map((r) => <li key={r}><code>{r}</code></li>)}</ul>
      )}
      {detail.warnings.length > 0 && (
        <ul className="kd-inv__warnings" aria-label={t("skills.warnings")}>
          {detail.warnings.map((w) => <li key={w}>{w}</li>)}
        </ul>
      )}
    </div>
  );
}

/** The editor of a user skill (or of a new one): frontmatter fields, the Markdown body with a preview, save, delete. */
function SkillEditor({ ctx, initial, detail, onCancel, onSaved, onDeleted }: {
  ctx: Ctx; initial: SkillFile; detail: SkillDetail | null; onCancel: () => void;
  onSaved: (detail: SkillDetail, oldName: string | null) => void; onDeleted: (restored: SkillItem | null) => void;
}) {
  const { t } = ctx;
  const [file, setFile] = useState<SkillFile>(initial);
  const [touched, setTouched] = useState(false);
  const [preview, setPreview] = useState(false);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [saved, setSaved] = useState(false);
  const isNew = detail === null;
  const problems = skillDraftProblems(file);
  const shown = touched ? problems : [];
  const changed = isNew || skillFileChanged(file, initial);
  const html = useMemo(() => (preview ? renderMarkdown(file.body) : ""), [preview, file.body]);
  const set = <K extends keyof SkillFile>(key: K, value: SkillFile[K]) => { setFile((f) => ({ ...f, [key]: value })); setTouched(true); setSaved(false); };

  const submit = async () => {
    setTouched(true);
    if (problems.length > 0) return;
    if (!changed) return onCancel();
    setBusy(true);
    setMessage(null);
    const r = isNew
      ? await send<SkillDetail>("POST", SKILLS_URL, skillPayload(file))
      : await send<SkillDetail>("PUT", contentUrl("skills", detail.name), skillPayload(file));
    setBusy(false);
    if (r.ok) {
      setSaved(true);
      onSaved(r.item, isNew ? null : detail.name);
    } else setMessage(r.message ?? t("inv.error.save"));
  };

  const remove = async () => {
    if (!detail) return;
    const question = detail.customized ? t("skills.restore.confirm", { name: detail.name }) : t("skills.delete.confirm", { name: detail.name });
    if (!window.confirm(question)) return;
    setBusy(true);
    setMessage(null);
    const r = await send<{ deleted: string; item: SkillItem | null }>("DELETE", contentUrl("skills", detail.name));
    setBusy(false);
    if (r.ok) onDeleted(r.item.item);
    else setMessage(r.message ?? t("inv.error.save"));
  };

  const problemText = (p: string) => t(`skills.problem.${p}` as "skills.problem.name.empty");

  return (
    <form className="kd-skill kd-inv__form" onSubmit={(e) => { e.preventDefault(); void submit(); }}>
      {detail?.customized && <p className="kd-inv__note">{t("skills.customized.note")}</p>}
      <div className="kd-inv__grid">
        <label>
          <span>{t("skills.field.name")}</span>
          <input className="kd-mono" value={file.name} disabled={busy} maxLength={64} spellCheck={false} aria-invalid={shown.some((p) => p.startsWith("name."))}
            onChange={(e) => set("name", e.target.value)} />
          <small className="kd-muted">{isNew ? t("skills.name.hint") : t("skills.name.renameHint")}</small>
        </label>
        <label>
          <span>{t("skills.field.argumentHint")}</span>
          <input value={file.argumentHint ?? ""} disabled={busy} placeholder={t("skills.argumentHint.placeholder")} onChange={(e) => set("argumentHint", e.target.value)} />
        </label>
      </div>
      <label>
        <span>{t("skills.field.description")}</span>
        <textarea rows={2} value={file.description} disabled={busy} aria-invalid={shown.includes("description.empty")} onChange={(e) => set("description", e.target.value)} />
      </label>
      <div className="kd-inv__grid">
        <label className="kd-inv__check">
          <input type="checkbox" checked={file.userInvocable} disabled={busy} onChange={(e) => set("userInvocable", e.target.checked)} />
          <span><code>user-invocable</code> — {t("skills.userInvocable.hint")}</span>
        </label>
        <label>
          <span><code>disable-model-invocation</code></span>
          <select value={disableChoice(file.disableModelInvocation)} disabled={busy} onChange={(e) => set("disableModelInvocation", disableValue(e.target.value as DisableChoice))}>
            <option value="true">{t("skills.disable.true")}</option>
            <option value="explicit">{t("skills.disable.explicit")}</option>
            <option value="false">{t("skills.disable.false")}</option>
          </select>
        </label>
      </div>
      {skillFileNobodyCanUse(file) && <p className="kd-inv__invalid" role="note">{t("inv.warn.nobody")}</p>}
      <div className="kd-inv__bodyhead">
        <span>{t("skills.field.body")}</span>
        <div className="kd-inv__seg" role="group" aria-label={t("skills.body.mode")}>
          <button type="button" aria-pressed={!preview} onClick={() => setPreview(false)}>{t("skills.body.edit")}</button>
          <button type="button" aria-pressed={preview} onClick={() => setPreview(true)}>{t("skills.body.preview")}</button>
        </div>
      </div>
      {preview ? (
        // renderMarkdown is the chat kit's static renderer: it sanitizes the HTML it produces.
        <div className="kd-inv__preview" dangerouslySetInnerHTML={{ __html: html }} />
      ) : (
        <textarea className="kd-mono kd-inv__body" rows={18} value={file.body} disabled={busy} spellCheck={false} aria-label={t("skills.field.body")}
          aria-invalid={shown.includes("body.empty")} onChange={(e) => set("body", e.target.value)} />
      )}
      {detail && <Resources detail={detail} ctx={ctx} />}
      {shown.length > 0 && (
        <ul className="kd-inv__invalid" role="alert">{shown.map((p) => <li key={p}>{problemText(p)}</li>)}</ul>
      )}
      {message && <p className="kd-inv__invalid" role="alert">{message}</p>}
      {saved && !changed && !message && <p className="kd-inv__ok" role="status">{t("skills.saved")}</p>}
      <div className="kd-inv__actions">
        <button type="submit" className="kd-inv__btn kd-inv__btn--primary" disabled={busy || (!isNew && !changed)}>{busy ? t("inv.saving") : isNew ? t("skills.create") : t("inv.save")}</button>
        <button type="button" className="kd-inv__btn" disabled={busy} onClick={onCancel}>{t("inv.cancel")}</button>
        {detail && (
          <button type="button" className="kd-inv__btn kd-inv__btn--danger" disabled={busy} onClick={() => void remove()}>
            {detail.customized ? t("skills.restoreOriginal") : t("skills.delete")}
          </button>
        )}
      </div>
    </form>
  );
}
