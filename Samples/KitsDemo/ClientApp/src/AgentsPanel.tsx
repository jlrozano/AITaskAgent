// Configuration → Agents: the agents of the system (the principal and the agent creator), of the catalog and of the
// library, each with its system prompt. A library agent is the user's file and is edited whole (description, profile,
// system prompt, tools and skills); a shipped one gets an override of its description, system prompt and profile in
// App_Data/agent-overrides («Restore original» removes it). The «Advanced» section shows the coordinator's own prompts.
import { useEffect, useRef, useState } from "react";
import { getJson } from "./api.ts";
import { useT } from "./i18n/react.tsx";
import {
  MAX_DESCRIPTION, agentChanges, descriptionProblem, nobodyCanUse, toggleName,
  type AgentDetail, type AgentItem, type PromptList, type SkillItem,
} from "./invocation.ts";
import { PROMPTS_URL, contentUrl, itemUrl, send } from "./invocationApi.ts";
import { DetailRow, Head, Name, RowError, Switch, Tail, TextBlock, toggleLabel, type Ctx } from "./invocationParts.tsx";

const COLS = 7;

export function AgentsPanel({ items, profiles, tools, skills, ctx, focus, onFocused }: {
  items: AgentItem[]; profiles: string[]; tools: string[]; skills: SkillItem[]; ctx: Ctx; focus: string | null; onFocused: () => void;
}) {
  const { t } = ctx;
  const [open, setOpen] = useState<string | null>(null);
  const table = useRef<HTMLTableElement>(null);

  // A link from another sub-tab (Commands → the creator) opens that agent and brings it into view.
  useEffect(() => {
    if (!focus || !items.some((a) => a.name === focus)) return;
    setOpen(focus);
    onFocused();
    requestAnimationFrame(() => table.current?.querySelector(`[data-agent="${CSS.escape(focus)}"]`)?.scrollIntoView({ block: "start", behavior: "smooth" }));
  }, [focus, items, onFocused]);

  return (
    <div className="kd-inv__panel">
      <p className="kd-muted kd-inv__intro">{t("agents.intro")}</p>
      {items.length === 0 ? (
        <p className="kd-inv__state kd-muted">{t("inv.empty.agents")}</p>
      ) : (
        <table className="kd-inv__table" ref={table}>
          <thead>
            <tr>
              <Head label={t("inv.col.name")} />
              <Head label={t("inv.col.description")} />
              <Head label={t("inv.col.origin")} />
              <Head label={t("inv.col.menu")} hint={t("inv.menu.hint")} />
              <Head label={t("inv.col.model")} hint={t("inv.model.agent.hint")} />
              <Head label={t("inv.col.state")} />
              <Head label={t("inv.col.prompt")} />
            </tr>
          </thead>
          <tbody>
            {items.flatMap((a) => {
              const busy = ctx.busy("agents", a.name);
              const isOpen = open === a.name;
              const na = a.flagsApplicable ? undefined : t(a.role === "principal" ? "agents.flags.na.principal" : "agents.flags.na.creator");
              return [
                <tr key={a.name} data-agent={a.name} className={isOpen ? "kd-inv__row--open" : undefined}>
                  <Name name={a.name} usage={null} />
                  <td>
                    <div>{a.description}</div>
                    <div className="kd-inv__meta kd-muted">{profileLine(t, a)}</div>
                    {a.flagsApplicable && nobodyCanUse(a) && <div className="kd-inv__invalid" role="note">{t("inv.warn.nobody")}</div>}
                  </td>
                  <td><AgentOrigin item={a} ctx={ctx} /></td>
                  <td><Switch checked={a.flagsApplicable && a.userInvocable} disabled={busy || !a.flagsApplicable} title={na} label={toggleLabel(t, "inv.col.menu", a.name)} onChange={(on) => void ctx.save("agents", a.name, { userInvocable: on }, { userInvocable: on })} /></td>
                  <td><Switch checked={a.flagsApplicable && a.modelInvocable} disabled={busy || !a.flagsApplicable} title={na} label={toggleLabel(t, "inv.col.model", a.name)} onChange={(on) => void ctx.save("agents", a.name, { modelInvocable: on }, { modelInvocable: on })} /></td>
                  {/* A library agent is its own file and a system agent has no flags: nothing to go back to. */}
                  <Tail ctx={ctx} kind="agents" item={a} restorable={a.defaults !== null}
                    extra={a.contentOverridden ? <span className="kd-chip" title={t("agents.customized.title")}>{t("agents.customized")}</span> : null} />
                  <td className="kd-inv__tail">
                    <button type="button" className="kd-inv__btn" aria-expanded={isOpen} onClick={() => setOpen(isOpen ? null : a.name)}>
                      {isOpen ? t("inv.close") : t("agents.viewPrompt")}
                    </button>
                  </td>
                </tr>,
                <RowError key={`${a.name}!`} ctx={ctx} kind="agents" name={a.name} cols={COLS} />,
                isOpen ? (
                  <DetailRow key={`${a.name}#`} cols={COLS} label={t("agents.detail", { name: a.name })}>
                    <AgentDetailView name={a.name} ctx={ctx} profiles={profiles} tools={tools} skills={skills} onClose={() => setOpen(null)} />
                  </DetailRow>
                ) : null,
              ];
            })}
          </tbody>
        </table>
      )}
      <AdvancedPrompts />
    </div>
  );
}

function profileLine(t: Ctx["t"], a: AgentItem): string {
  if (a.role === "principal") return t("agents.profile.flowChosen");
  if (a.origin === "library") return a.profile ? t("inv.profile.value", { profile: a.profile }) : a.model ? t("inv.model.value", { model: a.model }) : t("inv.profile.none");
  return a.profile ? t("agents.profile.pinned", { profile: a.profile }) : t("agents.profile.flow");
}

function AgentOrigin({ item, ctx }: { item: AgentItem; ctx: Ctx }) {
  const { t } = ctx;
  if (item.origin === "system") {
    return (
      <span className="kd-origin" data-origin="system" title={t(item.role === "principal" ? "agents.role.principal.title" : "agents.role.creator.title")}>
        {t("agents.origin.system")} · {t(item.role === "principal" ? "agents.role.principal" : "agents.role.creator")}
      </span>
    );
  }
  return <span className="kd-origin">{item.origin === "library" ? t("inv.origin.library") : t("inv.origin.catalog")}</span>;
}

/** Loads an agent's detail and shows its instructions (and what is added after them), with its editor on demand. */
function AgentDetailView({ name, ctx, profiles, tools, skills, onClose }: {
  name: string; ctx: Ctx; profiles: string[]; tools: string[]; skills: SkillItem[]; onClose: () => void;
}) {
  const { t } = ctx;
  const [detail, setDetail] = useState<AgentDetail | null | "error">(null);
  const [editing, setEditing] = useState(false);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [version, setVersion] = useState(0);

  useEffect(() => {
    let live = true;
    void getJson<AgentDetail>(itemUrl("agents", name)).then((d) => live && setDetail(d ?? "error"));
    return () => { live = false; };
  }, [name, version]);

  if (detail === null) return <p className="kd-muted" role="status">{t("inv.loading")}</p>;
  if (detail === "error") return <p role="alert">{t("agents.error.load")}</p>;

  const restore = async () => {
    if (!window.confirm(t("agents.restore.confirm", { name }))) return;
    setBusy(true);
    setMessage(null);
    const r = await send<AgentDetail>("DELETE", contentUrl("agents", name));
    setBusy(false);
    if (!r.ok) return setMessage(r.message ?? t("inv.error.save"));
    setDetail(r.item);
    const { systemPrompt: _p, tools: _t, skills: _s, mode: _m, original: _o, addedPrompts: _a, ...item } = r.item;
    ctx.update("agents", (l) => l.map((x) => (x.name === name ? item : x)));
  };

  if (editing) {
    return <AgentEditor detail={detail} ctx={ctx} profiles={profiles} tools={tools} skills={skills}
      onDone={(saved) => { setEditing(false); if (saved) setVersion((v) => v + 1); }} />;
  }

  const shipped = detail.origin !== "library";
  return (
    <div className="kd-agent">
      <p className="kd-inv__note kd-muted">{t(detail.role === "principal" ? "agents.note.principal" : detail.role === "creator" ? "agents.note.creator" : shipped ? "agents.note.catalog" : "agents.note.library")}</p>
      <dl className="kd-inv__fields">
        <dt>{t("inv.field.description")}</dt><dd>{detail.description}</dd>
        <dt>{t("inv.field.profile")}</dt><dd>{profileLine(t, detail)}{shipped && <span className="kd-muted"> · {t("agents.profile.simulated")}</span>}</dd>
        <dt>{t("agents.field.mode")}</dt><dd><code>{detail.mode}</code></dd>
        <dt>{t("agents.field.tools")}</dt><dd><Names names={detail.tools} ctx={ctx} /></dd>
        <dt>{t("agents.field.skills")}</dt><dd><Names names={detail.skills} ctx={ctx} /></dd>
      </dl>
      <h4 className="kd-inv__subtitle">{t("agents.field.systemPrompt")}</h4>
      <TextBlock text={detail.systemPrompt} label={t("agents.field.systemPrompt")} />
      {detail.addedPrompts.map((p) => (
        <details key={p.name} className="kd-inv__added">
          <summary>{t("agents.added", { name: p.name })} <span className="kd-muted">— {t(p.name === "principal-creation" ? "agents.added.principalCreation" : "agents.added.creator")}</span></summary>
          <TextBlock text={p.text} label={p.name} />
        </details>
      ))}
      {detail.original && (
        <details className="kd-inv__added">
          <summary>{t("agents.original")}</summary>
          <TextBlock text={detail.original.systemPrompt} label={t("agents.original")} />
        </details>
      )}
      {message && <p className="kd-inv__invalid" role="alert">{message}</p>}
      <div className="kd-inv__actions">
        <button type="button" className="kd-inv__btn kd-inv__btn--primary" disabled={busy} onClick={() => setEditing(true)}>{t("inv.edit")}</button>
        {detail.contentOverridden && (
          <button type="button" className="kd-inv__btn" disabled={busy} onClick={() => void restore()}>{t("agents.restoreOriginal")}</button>
        )}
        <button type="button" className="kd-inv__btn" onClick={onClose}>{t("inv.close")}</button>
      </div>
    </div>
  );
}

function Names({ names, ctx }: { names: string[]; ctx: Ctx }) {
  return names.length === 0 ? <span className="kd-muted">{ctx.t("skills.none")}</span> : (
    <span className="kd-chips">{names.map((n) => <span key={n} className="kd-chip">{n}</span>)}</span>
  );
}

/**
 * The edit of an agent: description, profile and system prompt for every one (a shipped agent saves them as an override;
 * the principal's profile is the flow's), plus tools and skills from pickers for a library agent.
 */
function AgentEditor({ detail, ctx, profiles, tools, skills, onDone }: {
  detail: AgentDetail; ctx: Ctx; profiles: string[]; tools: string[]; skills: SkillItem[]; onDone: (saved: boolean) => void;
}) {
  const { t } = ctx;
  const full = detail.editable;
  const [description, setDescription] = useState(detail.description);
  const [profile, setProfile] = useState(detail.profile ?? "");
  const [prompt, setPrompt] = useState(detail.systemPrompt);
  const [chosenTools, setTools] = useState(detail.tools);
  const [chosenSkills, setSkills] = useState(detail.skills);
  const [touched, setTouched] = useState(false);
  const busy = ctx.busy("agents", detail.name);
  const problem = descriptionProblem(description);
  const promptEmpty = prompt.trim().length === 0;
  const shown = touched ? problem : null;
  const options = profile && !profiles.includes(profile) ? [profile, ...profiles] : profiles;
  // A skill a model may never load (disable-model-invocation: true) cannot be granted; one already granted stays listed.
  const grantable = skills.filter((s) => s.defaults.modelInvocable || chosenSkills.includes(s.name)).map((s) => s.name);
  const toolList = [...new Set([...tools, ...chosenTools])];

  const submit = async () => {
    setTouched(true);
    if (problem || promptEmpty) return;
    const body = agentChanges(detail, { description, profile, systemPrompt: prompt, tools: chosenTools, skills: chosenSkills },
      { profileEditable: detail.profileEditable, fullEdit: full });
    if (Object.keys(body).length === 0) return onDone(false);
    // Not optimistic: the server may refuse the text or the profile, and the form must stay open with its message.
    if (await ctx.save("agents", detail.name, {}, body)) onDone(true);
  };

  return (
    <form className="kd-agent kd-inv__form" onSubmit={(e) => { e.preventDefault(); void submit(); }}>
      <p className="kd-inv__note kd-muted">{full ? t("agents.edit.library") : t("agents.edit.override")}</p>
      <label>
        <span>{t("inv.field.description")}</span>
        <textarea value={description} rows={2} maxLength={MAX_DESCRIPTION + 200} disabled={busy} aria-invalid={shown !== null} onChange={(e) => { setDescription(e.target.value); setTouched(true); }} />
      </label>
      <div className="kd-inv__editmeta">
        <span className={shown ? "kd-inv__invalid" : "kd-muted"} role={shown ? "alert" : undefined}>
          {shown === "empty" ? t("inv.desc.empty") : shown === "tooLong" ? t("inv.desc.tooLong", { max: MAX_DESCRIPTION }) : ""}
        </span>
        <span className="kd-muted">{t("inv.desc.counter", { count: description.trim().length, max: MAX_DESCRIPTION })}</span>
      </div>
      <label className="kd-inv__profile" title={detail.profileEditable ? undefined : t("agents.profile.na")}>
        <span>{t("inv.field.profile")}</span>
        <select value={profile} disabled={busy || !detail.profileEditable} onChange={(e) => setProfile(e.target.value)}>
          {full
            ? !detail.profile && <option value="">{detail.model ? t("inv.profile.ownModel", { model: detail.model }) : t("inv.profile.none")}</option>
            : <option value="">{detail.role === "principal" ? t("agents.profile.flowChosen") : t("agents.profile.flowOption")}</option>}
          {options.map((p) => <option key={p} value={p}>{p}</option>)}
        </select>
      </label>
      <label>
        <span>{t("agents.field.systemPrompt")}</span>
        <textarea className="kd-mono kd-inv__body" rows={18} value={prompt} disabled={busy} spellCheck={false} aria-invalid={touched && promptEmpty}
          onChange={(e) => { setPrompt(e.target.value); setTouched(true); }} />
      </label>
      {touched && promptEmpty && <p className="kd-inv__invalid" role="alert">{t("agents.prompt.empty")}</p>}
      {full && (
        <div className="kd-inv__grid">
          <Picker legend={t("agents.field.tools")} names={toolList} chosen={chosenTools} disabled={busy} onChange={setTools} ctx={ctx} />
          <Picker legend={t("agents.field.skills")} names={grantable} chosen={chosenSkills} disabled={busy} onChange={setSkills} ctx={ctx} />
        </div>
      )}
      <div className="kd-inv__actions">
        <button type="submit" className="kd-inv__btn kd-inv__btn--primary" disabled={busy}>{busy ? t("inv.saving") : t("inv.save")}</button>
        <button type="button" className="kd-inv__btn" disabled={busy} onClick={() => onDone(false)}>{t("inv.cancel")}</button>
      </div>
    </form>
  );
}

function Picker({ legend, names, chosen, disabled, onChange, ctx }: {
  legend: string; names: string[]; chosen: string[]; disabled: boolean; onChange: (names: string[]) => void; ctx: Ctx;
}) {
  return (
    <fieldset className="kd-inv__picker">
      <legend>{legend}</legend>
      {names.length === 0 ? <span className="kd-muted">{ctx.t("skills.none")}</span> : names.map((n) => (
        <label key={n} className="kd-inv__check">
          <input type="checkbox" checked={chosen.includes(n)} disabled={disabled} onChange={(e) => onChange(toggleName(chosen, n, e.target.checked))} />
          <code>{n}</code>
        </label>
      ))}
    </fieldset>
  );
}

/** «Advanced»: the coordinator's prompt templates (the package's, those the demo replaces) and the demo's own texts, read only. */
function AdvancedPrompts() {
  const { t, lang } = useT();
  const [open, setOpen] = useState(false);
  const [list, setList] = useState<PromptList | null | "error">(null);
  const [chosen, setChosen] = useState<string | null>(null);

  useEffect(() => {
    if (!open) return;
    let live = true;
    setList(null);
    void getJson<PromptList>(PROMPTS_URL).then((l) => live && setList(l ?? "error"));
    return () => { live = false; };
  }, [open, lang]);

  const items = list && list !== "error" ? list.items : [];
  const current = items.find((p) => p.name === chosen) ?? items[0];
  return (
    <details className="kd-inv__advanced" onToggle={(e) => setOpen((e.target as HTMLDetailsElement).open)}>
      <summary>{t("prompts.title")}</summary>
      <p className="kd-muted">{t("prompts.note", { directory: list && list !== "error" && list.directory ? list.directory : "agents/coordinator/<lang>" })}</p>
      {list === null ? <p className="kd-muted" role="status">{t("inv.loading")}</p> : list === "error" ? <p role="alert">{t("prompts.error")}</p> : (
        <>
          {list.problem && <p className="kd-inv__invalid" role="alert">{list.problem}</p>}
          <div className="kd-inv__prompts">
            <ul className="kd-inv__promptlist" aria-label={t("prompts.list")}>
              {items.map((p) => (
                <li key={p.name}>
                  <button type="button" aria-current={current?.name === p.name} onClick={() => setChosen(p.name)}>
                    <code>{p.name}</code>
                    <span className="kd-origin" data-origin={p.source}>{t(`prompts.source.${p.source}`)}</span>
                  </button>
                </li>
              ))}
            </ul>
            {current && (
              <div className="kd-inv__promptview">
                <p className="kd-muted">{t(`prompts.source.${current.source}.title`)}</p>
                <TextBlock text={current.text} label={current.name} />
              </div>
            )}
          </div>
        </>
      )}
    </details>
  );
}
