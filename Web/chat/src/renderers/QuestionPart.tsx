import { useEffect, useState } from "react";
import { defaultLabels, fmt } from "../labels.ts";
import type { AnswerItem, QuestionItem } from "../protocol.ts";
import type { RendererProps } from "../registry.ts";
import type { QuestionPart as Part } from "../state.ts";

function itemsOf(q: Part["question"]): QuestionItem[] {
  if (q.questions && q.questions.length > 0) return q.questions;
  return [{ question: q.question, ...(q.header ? { header: q.header } : {}), multiSelect: q.multiSelect === true, options: (q.options ?? []).map((label) => ({ label })) }];
}

/**
 * Pregunta del asistente: aprobación (Aprobar/Rechazar), opciones (una o varias preguntas) o texto libre. La respuesta cierra el turno
 * anterior y entra como mensaje nuevo. Texto libre del usuario, siempre disponible:
 * - selección única: «Otra respuesta…» en cada pregunta (sustituye a la opción marcada);
 * - aprobación y selección múltiple de una sola pregunta: «Comentario adicional» al final (`comment`);
 * - varias preguntas: «Instrucciones adicionales» al final (`comment`), independientes de las respuestas.
 */
export function QuestionPart(props: RendererProps<Part>) {
  return isForm(props.part.question) ? <QuestionForm {...props} /> : <QuestionClassic {...props} />;
}

function QuestionClassic({ part, ctx }: RendererProps<Part>) {
  const q = part.question;
  const l = ctx.labels;
  const items = itemsOf(q);
  const [picked, setPicked] = useState<string[][]>(() => items.map(() => []));
  const [other, setOther] = useState<string[]>(() => items.map(() => ""));
  const [text, setText] = useState("");
  const [comment, setComment] = useState("");

  if (part.answered !== undefined) {
    return (
      <section className="atc-question atc-answered">
        <p>{q.question}</p>
        <p className="atc-status">{part.answered}</p>
      </section>
    );
  }

  const disabled = ctx.busy;
  const note = comment.trim();
  const withNote = (summary: string) => (note ? `${summary} · ${note}` : summary);
  const noteField = (label: string) => (
    <label className="atc-comment">
      {label}
      <textarea aria-label={label} value={comment} disabled={disabled} onChange={(e) => setComment(e.target.value)} />
    </label>
  );

  if (q.kind === "approval") {
    const decide = (approved: boolean, summary: string) => ctx.answerQuestion(part.id, { approved, ...(note ? { comment: note } : {}) }, withNote(summary));
    return (
      <section className="atc-question" data-kind="approval">
        <p>{q.question}</p>
        {noteField(l.comment)}
        <div className="atc-actions">
          <button type="button" className="atc-primary" disabled={disabled} onClick={() => decide(true, l.approve)}>{l.approve}</button>
          <button type="button" disabled={disabled} onClick={() => decide(false, l.reject)}>{l.reject}</button>
        </div>
      </section>
    );
  }

  const hasOptions = items.some((i) => (i.options?.length ?? 0) > 0);
  if (!hasOptions) {
    return (
      <section className="atc-question" data-kind="clarification">
        <p>{q.question}</p>
        <textarea aria-label={q.question} value={text} onChange={(e) => setText(e.target.value)} />
        <div className="atc-actions">
          <button type="button" className="atc-primary" disabled={disabled || text.trim() === ""} onClick={() => ctx.answerQuestion(part.id, { text: text.trim() }, text.trim())}>{l.answer}</button>
        </div>
      </section>
    );
  }

  const single = items.length === 1;
  const quick = single && items[0]!.multiSelect !== true; // una pregunta de selección única: pulsar una opción responde
  const rowOf = (qi: number): string[] => (other[qi]!.trim() !== "" ? [other[qi]!.trim()] : picked[qi]!);
  const toggle = (qi: number, label: string) => {
    setOther((cur) => cur.map((t, k) => (k === qi ? "" : t)));
    setPicked((cur) => cur.map((sel, k) => (k !== qi ? sel : items[qi]!.multiSelect ? (sel.includes(label) ? sel.filter((x) => x !== label) : [...sel, label]) : [label])));
  };
  const typeOther = (qi: number, value: string) => {
    setOther((cur) => cur.map((t, k) => (k === qi ? value : t)));
    if (value.trim() !== "") setPicked((cur) => cur.map((sel, k) => (k === qi ? [] : sel)));
  };
  const submit = (answers: string[][]) => {
    const summary = answers.map((a) => a.join(", ")).join(" · ");
    ctx.answerQuestion(part.id, { answers, ...(note ? { comment: note } : {}) }, withNote(summary));
  };
  const rows = items.map((_, qi) => rowOf(qi));
  const needsButton = !quick || other[0]!.trim() !== "";
  return (
    <section className="atc-question" data-kind="choice">
      {items.map((item, qi) => (
        <fieldset key={qi}>
          <legend>{item.question}</legend>
          {item.options!.map((o) => (
            <label key={o.label} className="atc-option">
              <input
                type={item.multiSelect ? "checkbox" : "radio"}
                name={`${part.id}-${qi}`}
                disabled={disabled}
                checked={picked[qi]!.includes(o.label)}
                onChange={() => (quick ? submit([[o.label]]) : toggle(qi, o.label))}
              />{" "}
              {o.label}
              {o.recommended ? <em> ★</em> : null}
              {o.description ? <small> {o.description}</small> : null}
            </label>
          ))}
          {item.multiSelect ? null : (
            <input type="text" aria-label={l.otherAnswer} placeholder={l.otherAnswer} value={other[qi]} disabled={disabled} onChange={(e) => typeOther(qi, e.target.value)} />
          )}
        </fieldset>
      ))}
      {single && items[0]!.multiSelect === true ? noteField(l.comment) : null}
      {single ? null : noteField(l.instructions)}
      {needsButton ? (
        <div className="atc-actions">
          <button type="button" className="atc-primary" disabled={disabled || rows.some((s) => s.length === 0)} onClick={() => submit(rows)}>{l.answer}</button>
        </div>
      ) : null}
    </section>
  );
}

// ---------------------------------------------------------------- formulario por elementos (aditivo)

/** Un formulario por elementos: elementos con `id`, un formulario `final` o elementos con valores opacos o texto libre. Lo demás se pinta como siempre. */
function isForm(q: Part["question"]): boolean {
  return q.final === true || (q.questions ?? []).some((i) => i.id !== undefined || i.allowText === true || (i.options ?? []).some((o) => o.value !== undefined));
}

interface FormState { picked: Record<string, string[]>; text: Record<string, string>; confirmed: Record<string, boolean>; comment: string; sent: Record<string, string> }
const EMPTY: FormState = { picked: {}, text: {}, confirmed: {}, comment: "", sent: {} };
const STORE_PREFIX = "atc.form:";
const memory = new Map<string, FormState>();

/** Lo marcado de un formulario se guarda por su `callId` (memoria y sessionStorage): repintar el chat o recargar la página no lo pierde. */
function recall(key: string): FormState {
  const m = memory.get(key);
  if (m) return m;
  try {
    const raw = globalThis.sessionStorage?.getItem(STORE_PREFIX + key);
    return raw ? { ...EMPTY, ...(JSON.parse(raw) as Partial<FormState>) } : EMPTY;
  } catch {
    return EMPTY;
  }
}
function remember(key: string, s: FormState): void {
  memory.set(key, s);
  try {
    globalThis.sessionStorage?.setItem(STORE_PREFIX + key, JSON.stringify(s));
  } catch {
    // sin almacenamiento: solo en memoria
  }
}

const keyOf = (item: QuestionItem, i: number) => item.id ?? String(i);
const valueOf = (o: { label: string; value?: string }) => o.value ?? o.label;

/**
 * Formulario de preguntas o elementos (petición HITL o dentro de una respuesta final): opciones con valor opaco, texto libre por elemento, confirmación explícita
 * de las opciones que la piden y un solo envío con todas las respuestas (`items`, más `answers` para los servidores que no lo conocen). El kit no interpreta los valores.
 */
function QuestionForm({ part, ctx }: RendererProps<Part>) {
  const q = part.question;
  const l = ctx.labels;
  const items = itemsOf(q);
  const key = q.callId;
  const [s, setS] = useState<FormState>(() => recall(key));
  useEffect(() => remember(key, s), [key, s]);
  if (part.answered !== undefined) {
    return (
      <section className="atc-question atc-answered">
        <p>{q.question}</p>
        <p className="atc-status">{part.answered}</p>
      </section>
    );
  }
  const disabled = ctx.busy;
  const open = items.map((item, i) => ({ item, k: keyOf(item, i) })).filter(({ item, k }) => item.answered === undefined && s.sent[k] === undefined);
  const chosen = (k: string) => s.picked[k] ?? [];
  const typed = (k: string) => (s.text[k] ?? "").trim();
  const optionsOf = (item: QuestionItem) => item.options ?? [];
  const selected = (item: QuestionItem, k: string) => optionsOf(item).filter((o) => chosen(k).includes(valueOf(o)));
  const answeredItem = ({ item, k }: { item: QuestionItem; k: string }) => chosen(k).length > 0 || (optionsOf(item).length === 0 && typed(k) !== "") || (item.options === undefined && typed(k) !== "") || (!item.allowText && typed(k) !== "");
  const problem = ({ item, k }: { item: QuestionItem; k: string }) =>
    selected(item, k).some((o) => o.needsText) && typed(k) === "" ? l.formNeedsText : selected(item, k).some((o) => o.confirm) && s.confirmed[k] !== true ? (selected(item, k).find((o) => o.confirm)!.confirm as string) : null;
  const ready = open.filter(answeredItem);
  const blocked = ready.some((x) => problem(x) !== null);
  const partial = q.final === true || q.partial === true;
  const canSend = !disabled && ready.length > 0 && !blocked && (partial || ready.length === open.length);
  const set = (patch: Partial<FormState>) => setS((cur) => ({ ...cur, ...patch }));
  const toggle = (item: QuestionItem, k: string, value: string) => {
    const cur = chosen(k);
    const next = item.multiSelect ? (cur.includes(value) ? cur.filter((x) => x !== value) : [...cur, value]) : [value];
    set({ picked: { ...s.picked, [k]: next }, confirmed: { ...s.confirmed, [k]: false } });
  };
  const submit = () => {
    const note = s.comment.trim();
    const answerItems: AnswerItem[] = ready.map(({ k }) => ({ id: k, ...(chosen(k).length > 0 ? { values: chosen(k) } : {}), ...(typed(k) ? { text: typed(k) } : {}), ...(s.confirmed[k] ? { confirmed: true } : {}) }));
    const answers = items.map((item, i) => {
      const k = keyOf(item, i);
      const labels = selected(item, k).map((o) => o.label);
      return labels.length > 0 ? labels : typed(k) ? [typed(k)] : [];
    });
    const lines = ready.map(({ item, k }) => {
      const labels = selected(item, k).map((o) => o.label).join(", ");
      return (item.header ?? item.question) + ": " + [labels, typed(k)].filter((x) => x !== "").join(" — ");
    });
    const summary = lines.join(" · ") + (note ? " · " + note : "");
    const sent = { ...s.sent };
    for (const { item, k } of ready) sent[k] = [selected(item, k).map((o) => o.label).join(", "), typed(k)].filter((x) => x !== "").join(" — ");
    setS({ ...EMPTY, sent });
    ctx.answerQuestion(part.id, { answers, items: answerItems, ...(note ? { comment: note } : {}) }, summary);
  };
  return (
    <section className="atc-question atc-form" data-kind="form">
      <p>{q.question}</p>
      <ol className="atc-form-items">
        {items.map((item, i) => {
          const k = keyOf(item, i);
          const done = item.answered ?? (s.sent[k] !== undefined ? l.formSent + ": " + s.sent[k] : undefined);
          const p = done === undefined ? problem({ item, k }) : null;
          const confirmText = selected(item, k).find((o) => o.confirm)?.confirm;
          return (
            <li key={k} className={done !== undefined ? "atc-form-item atc-answered" : "atc-form-item"} data-item={k}>
              <fieldset>
                <legend>{item.header ? <strong>{item.header} </strong> : null}{item.question}</legend>
                {item.description ? <p className="atc-form-description" style={{ whiteSpace: "pre-wrap" }}>{item.description}</p> : null}
                {done !== undefined ? <p className="atc-status">{done}</p> : <>
                  {optionsOf(item).map((o) => (
                    <label key={valueOf(o)} className="atc-option" title={o.disabled}>
                      <input
                        type={item.multiSelect ? "checkbox" : "radio"}
                        name={key + ":" + k}
                        disabled={disabled || o.disabled !== undefined}
                        checked={chosen(k).includes(valueOf(o))}
                        onChange={() => toggle(item, k, valueOf(o))}
                      />{" "}
                      {o.label}
                      {o.recommended ? <em> ★</em> : null}
                      {o.description ? <small> {o.description}</small> : null}
                    </label>
                  ))}
                  {item.allowText || optionsOf(item).length === 0 ? (
                    <textarea aria-label={(item.textLabel ?? l.formText) + " · " + item.question} placeholder={item.textLabel ?? (optionsOf(item).length === 0 ? l.answer : l.formText)} value={s.text[k] ?? ""} disabled={disabled}
                      onChange={(e) => set({ text: { ...s.text, [k]: e.target.value } })} />
                  ) : null}
                  {confirmText ? (
                    <label className="atc-option atc-confirm">
                      <input type="checkbox" checked={s.confirmed[k] === true} disabled={disabled} onChange={(e) => set({ confirmed: { ...s.confirmed, [k]: e.target.checked } })} /> {confirmText}
                    </label>
                  ) : null}
                  {p && chosen(k).length > 0 ? <p className="atc-status">{p}</p> : null}
                </>}
              </fieldset>
            </li>
          );
        })}
      </ol>
      {open.length > 0 ? <>
        <label className="atc-comment">
          {l.instructions}
          <textarea aria-label={l.instructions} value={s.comment} disabled={disabled} onChange={(e) => set({ comment: e.target.value })} />
        </label>
        <div className="atc-actions">
          <button type="button" className="atc-primary" disabled={!canSend} onClick={submit}>{fmt(l.formSubmitProgress ?? defaultLabels.formSubmitProgress, { label: q.submitLabel ?? l.formSubmit, n: ready.length, m: open.length })}</button>
        </div>
      </> : null}
    </section>
  );
}
