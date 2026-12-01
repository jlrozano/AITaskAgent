import { useState } from "react";
import type { QuestionItem } from "../protocol.ts";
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
export function QuestionPart({ part, ctx }: RendererProps<Part>) {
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
