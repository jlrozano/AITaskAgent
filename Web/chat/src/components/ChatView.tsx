import type { FeedbackLevel } from "../feedback.ts";
import { useEffect, useMemo, useRef, useState, type FormEvent, type ReactNode } from "react";
import { defaultLabels, type Labels } from "../labels.ts";
import type { MarkdownOptions } from "../markdown.tsx";
import type { NoticeRenderers, RendererContext, RendererRegistry } from "../registry.ts";
import { defaultRenderers } from "../renderers/index.ts";
import type { ChatMessage } from "../state.ts";
import type { UseChat } from "../useChat.ts";
import type { TransformEvent } from "../transform.ts";
import { MessageList } from "./MessageList.tsx";

/** Lo que recibe un `composer` propio del anfitrión para enviar y parar sin conocer el hook. */
export interface ChatComposerApi {
  send(text: string): void;
  cancel(): void;
  busy: boolean;
  labels: Labels;
}

export interface ChatViewProps {
  /** Resultado de `useChat`. */
  chat: UseChat;
  /** Contenido sobre la lista de mensajes (título, acciones, avisos): lo pone el anfitrión. */
  header?: ReactNode;
  /** Mensajes que se pintan en vez de `chat.state.messages` (p. ej. una conversación guardada más los del turno en vivo). */
  messages?: ChatMessage[];
  /** Contenido que sustituye al texto `labels.empty` cuando no hay mensajes (bienvenida). */
  emptyState?: ReactNode;
  /** Sustituye al cuadro de texto y los botones Enviar/Detener (adjuntos, contador…). Con función, recibe `send`/`cancel`/`busy`. Por defecto, el cuadro del kit. */
  composer?: ReactNode | ((api: ChatComposerApi) => ReactNode);
  /** Clase extra en el contenedor raíz (`atc-chat`). */
  className?: string;
  renderers?: RendererRegistry;
  labels?: Partial<Labels>;
  /** Contenido extra sobre el cuadro de texto (selector de modelo, interruptores…): lo pone el anfitrión. */
  toolbar?: React.ReactNode;
  /** Plugins (Mermaid, código…), componentes y rehype extra para el markdown del renderizador `text`, sin sustituirlo. */
  markdown?: MarkdownOptions;
  /** Renderizador por `code` de aviso; el que no coincida usa `renderers.notice`. */
  noticeRenderers?: NoticeRenderers;
  /** Herramientas con botón de icono que abre una modal con su entrada y salida (visor JSON), en vez de los argumentos en línea. Por defecto no. */
  toolInspector?: boolean;
  /** Hook previo al reductor para cada evento del servidor (ver `TransformEvent`); registra su valor en `chat` (`setTransformEvent`). */
  transformEvent?: TransformEvent;
  /** Filtros de presentación (por defecto true), posteriores al hook: `false` oculta el razonamiento / los nodos de tool. */
  showThinking?: boolean;
  showToolCalls?: boolean;
  /** Nivel de feedback: `minimal` (solo pasos), `normal` (+ llamadas a tools), `detailed` (+ razonamiento, entrada/salida de tools). Un filtro explícito gana. Sin nivel, el comportamiento de siempre. */
  feedbackLevel?: FeedbackLevel;
  /** Sustituyen a los de `chat` (`chat.retry` / `chat.canRetry`) para el botón «Reintentar» del error; sin ellos, los del hook. */
  retryTurn?: RendererContext["retryTurn"];
  canRetry?: RendererContext["canRetry"];
}

/** Vista completa: lista de mensajes, cuadro de texto y botón Enviar/Detener. */
export function ChatView({ chat, header, messages, emptyState, composer, className, renderers = defaultRenderers, labels, toolbar, markdown, noticeRenderers, toolInspector, transformEvent, showThinking, showToolCalls, feedbackLevel, retryTurn, canRetry }: ChatViewProps) {
  const setHook = chat.setTransformEvent;
  useEffect(() => {
    if (transformEvent === undefined) return undefined;
    setHook(transformEvent);
    return () => setHook(undefined);
  }, [transformEvent, setHook]);
  const l = useMemo<Labels>(() => ({ ...defaultLabels, ...labels }), [labels]);
  const [text, setText] = useState("");
  const busy = chat.state.busy;
  // Tras «Reintentar» el botón desaparece (el turno fallido deja de ser el último): el foco pasa a «Detener», el control del turno en curso.
  const stopRef = useRef<HTMLButtonElement>(null);
  const focusStop = useRef(false);
  useEffect(() => {
    if (busy && focusStop.current) {
      focusStop.current = false;
      stopRef.current?.focus();
    }
  }, [busy]);
  // Dependencias sueltas (no `chat`, que cambia a cada evento): el contexto solo cambia cuando cambia algo que pinta, y la
  // lista no vuelve a pintar todos los mensajes a cada token.
  const { retry, canRetry: canRetryDefault, applyProposal, discardProposal, answerPart } = chat;
  // Una pregunta se busca en el turno en vivo y, si no, en los mensajes que pinta el anfitrión (un formulario de un turno anterior).
  const liveRef = useRef(chat.state.messages);
  liveRef.current = chat.state.messages;
  const shownRef = useRef(messages);
  shownRef.current = messages;
  const answerQuestion = useMemo(
    () => (id: string, a: Parameters<RendererContext["answerQuestion"]>[1], s: string) => {
      const find = (list: ChatMessage[] | undefined) => list?.flatMap((m) => m.parts).find((p) => p.id === id);
      const part = find(liveRef.current) ?? find(shownRef.current);
      if (part && part.type === "question") void answerPart(part, a, s);
    },
    [answerPart],
  );
  const ctx = useMemo<RendererContext>(
    () => ({ labels: l, busy, ...(toolInspector !== undefined ? { toolInspector } : {}), ...(showThinking !== undefined ? { showThinking } : {}), ...(showToolCalls !== undefined ? { showToolCalls } : {}), ...(feedbackLevel ? { feedbackLevel } : {}), ...(markdown ? { markdown } : {}), applyProposal: (id) => void applyProposal(id), discardProposal: (id) => void discardProposal(id), answerQuestion, retryTurn: retryTurn ?? ((id) => { focusStop.current = true; void retry(id); }), canRetry: canRetry ?? canRetryDefault }),
    [l, busy, markdown, toolInspector, showThinking, showToolCalls, feedbackLevel, applyProposal, discardProposal, answerQuestion, retryTurn, canRetry, retry, canRetryDefault],
  );
  const submit = (e: FormEvent) => {
    e.preventDefault();
    if (busy || !text.trim()) return;
    const t = text;
    setText("");
    void chat.send(t);
  };
  const shown = messages ?? chat.state.messages;
  const composerApi: ChatComposerApi = { send: (t) => void chat.send(t), cancel: () => void chat.cancel(), busy, labels: l };
  return (
    <div className={className ? `atc-chat ${className}` : "atc-chat"}>
      {header}
      {shown.length === 0 && emptyState !== undefined ? emptyState : <MessageList messages={shown} ctx={ctx} renderers={renderers} noticeRenderers={noticeRenderers} />}
      {toolbar}
      {composer !== undefined ? (
        typeof composer === "function" ? composer(composerApi) : composer
      ) : (
        <form className="atc-composer" onSubmit={submit}>
          <textarea
            aria-label={l.placeholder}
            placeholder={l.placeholder}
            value={text}
            disabled={busy}
            onChange={(e) => setText(e.target.value)}
            onKeyDown={(e) => {
              // Durante una composición (IME: japonés, chino, acentos muertos…) Enter confirma el texto, no envía.
              if (e.key === "Enter" && !e.shiftKey && !e.nativeEvent.isComposing && e.keyCode !== 229) submit(e);
            }}
          />
          {busy ? (
            <button type="button" ref={stopRef} onClick={() => void chat.cancel()}>{l.stop}</button>
          ) : (
            <button type="submit" className="atc-primary" disabled={!text.trim()}>{l.send}</button>
          )}
        </form>
      )}
    </div>
  );
}
