import type { FeedbackLevel } from "../feedback.ts";
import { useEffect, useMemo, useRef, useState, type FormEvent, type ReactNode } from "react";
import { defaultLabels, type Labels } from "../labels.ts";
import type { MarkdownOptions } from "../markdown.tsx";
import type { NoticeRenderers, RendererContext, RendererRegistry } from "../registry.ts";
import { defaultRenderers } from "../renderers/index.ts";
import type { ChatMessage } from "../state.ts";
import type { UseChat } from "../useChat.ts";
import type { TransformEvent } from "../transform.ts";
import { ActivityStrip, type ActivityItem } from "./ActivityStrip.tsx";
import { MessageList } from "./MessageList.tsx";
import { useSlashMenu, type SlashEntry } from "./SlashMenu.tsx";

/** Lo que recibe un `composer` propio del anfitrión para enviar y parar sin conocer el hook. */
export interface ChatComposerApi {
  send(text: string): void;
  cancel(): void;
  busy: boolean;
  labels: Labels;
  /**
   * Las `slashEntries` de ChatView: el cuadro propio pone el menú `/` con `useSlashMenu` (ver ese hook), en un componente
   * suyo (un hook no se puede llamar dentro de la función `composer`).
   */
  slashEntries?: readonly SlashEntry[];
}

/** Un adjunto pendiente del próximo mensaje: ya subido (o subiendo) por el anfitrión. */
export interface ChatAttachmentItem {
  id: string;
  name: string;
  /** Tipo (MIME o el que use el anfitrión): se muestra en el título del chip. */
  kind?: string;
  /** Tamaño en bytes. */
  size?: number;
}

/** Adjuntos dentro del cuadro de mensaje por defecto. La subida y el borrado los hace el anfitrión. */
export interface ChatAttachments {
  items: ChatAttachmentItem[];
  /** Ficheros elegidos con el clip, soltados sobre el cuadro o imágenes pegadas en el texto. */
  onAdd(files: File[]): void | Promise<void>;
  onRemove(id: string): void;
  /** Igual que `accept` de `<input type="file">`. */
  accept?: string;
  /** Error de la última subida: se muestra bajo el cuadro con `role="alert"`. */
  error?: string;
  /** Subida en curso: desactiva el clip. */
  busy?: boolean;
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
  /** Adjuntos en el cuadro por defecto (clip, chips, soltar y pegar imágenes). Se ignora si se pasa `composer`. */
  attachments?: ChatAttachments;
  /** Clase extra en el contenedor raíz (`atc-chat`). */
  className?: string;
  renderers?: RendererRegistry;
  labels?: Partial<Labels>;
  /** Contenido extra sobre el cuadro de texto (selector de modelo, interruptores…): lo pone el anfitrión. */
  toolbar?: React.ReactNode;
  /** Lo que está en curso (subagentes, tareas en segundo plano): una franja entre la lista y `toolbar`/cuadro de texto, una línea por elemento. Sin la prop o con la lista vacía no ocupa espacio. */
  activity?: readonly ActivityItem[];
  /** Líneas visibles de la franja `activity` como máximo; con más, se desplaza. Por defecto 3. */
  activityMaxLines?: number;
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
  /**
   * Menú `/` del cuadro de mensaje por defecto: al escribir `/` al principio se abre con estas entradas (comandos y skills),
   * filtra por lo escrito y, al elegir una (Enter, Tab o clic), deja `/nombre ` en el cuadro. Sin la prop, no hay menú. Con
   * un `composer` propio, le llegan en `ChatComposerApi.slashEntries` para que monte el menú con `useSlashMenu`.
   */
  slashEntries?: readonly SlashEntry[];
}

/** Vista completa: lista de mensajes, cuadro de texto y botón Enviar/Detener. */
export function ChatView({ chat, header, messages, emptyState, composer, attachments, className, renderers = defaultRenderers, labels, toolbar, activity, activityMaxLines, markdown, noticeRenderers, toolInspector, transformEvent, showThinking, showToolCalls, feedbackLevel, retryTurn, canRetry, slashEntries }: ChatViewProps) {
  const setHook = chat.setTransformEvent;
  useEffect(() => {
    if (transformEvent === undefined) return undefined;
    setHook(transformEvent);
    return () => setHook(undefined);
  }, [transformEvent, setHook]);
  const l = useMemo<Labels>(() => ({ ...defaultLabels, ...labels }), [labels]);
  const [text, setText] = useState("");
  const busy = chat.state.busy;
  const slash = useSlashMenu(slashEntries, text, setText, l);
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
  const fileRef = useRef<HTMLInputElement>(null);
  const [dragging, setDragging] = useState(false);
  const addFiles = (files: File[]) => {
    if (attachments && files.length > 0) void attachments.onAdd(files);
  };
  const dropProps = attachments
    ? {
        onDragOver: (e: React.DragEvent) => {
          if (!Array.from(e.dataTransfer.types).includes("Files")) return;
          e.preventDefault();
          setDragging(true);
        },
        onDragLeave: (e: React.DragEvent) => {
          if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setDragging(false);
        },
        onDrop: (e: React.DragEvent) => {
          e.preventDefault();
          setDragging(false);
          addFiles(Array.from(e.dataTransfer.files));
        },
      }
    : {};
  const shown = messages ?? chat.state.messages;
  const composerApi: ChatComposerApi = { send: (t) => void chat.send(t), cancel: () => void chat.cancel(), busy, labels: l, slashEntries };
  return (
    <div className={className ? `atc-chat ${className}` : "atc-chat"}>
      {header}
      {shown.length === 0 && emptyState !== undefined ? emptyState : <MessageList messages={shown} ctx={ctx} renderers={renderers} noticeRenderers={noticeRenderers} />}
      {activity !== undefined && <ActivityStrip items={activity} maxLines={activityMaxLines} labels={l} />}
      {toolbar}
      {composer !== undefined ? (
        typeof composer === "function" ? composer(composerApi) : composer
      ) : (
        <form className={attachments ? `atc-composer atc-has-attachments${dragging ? " is-dragging" : ""}` : "atc-composer"} onSubmit={submit} {...dropProps}>
          {attachments && (
            <>
              <button type="button" className="atc-attach" aria-label={l.attach} title={l.attach} disabled={attachments.busy} onClick={() => fileRef.current?.click()}>
                <svg viewBox="0 0 24 24" width="18" height="18" aria-hidden="true" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round"><path d="M21.44 11.05l-9.19 9.19a6 6 0 0 1-8.49-8.49l9.19-9.19a4 4 0 0 1 5.66 5.66l-9.2 9.19a2 2 0 0 1-2.83-2.83l8.49-8.48" /></svg>
              </button>
              <input ref={fileRef} type="file" multiple hidden accept={attachments.accept} data-testid="atc-attach-input" onChange={(e) => { addFiles(Array.from(e.target.files ?? [])); e.target.value = ""; }} />
            </>
          )}
          <div className="atc-composer-field">
          {attachments && attachments.items.length > 0 && (
            <ul className="atc-attach-chips" aria-label={l.pendingAttachments}>
              {attachments.items.map((a) => (
                <li key={a.id} className="atc-attach-chip" title={[a.kind, a.size !== undefined ? `${a.size} bytes` : undefined].filter(Boolean).join(", ") || undefined}>
                  <span className="atc-attach-name">{a.name}</span>
                  <button type="button" aria-label={`${l.removeAttachment} ${a.name}`} onClick={() => attachments.onRemove(a.id)}>×</button>
                </li>
              ))}
            </ul>
          )}
          {slash.menu}
          <textarea
            {...slash.inputProps}
            aria-label={l.placeholder}
            placeholder={l.placeholder}
            value={text}
            disabled={busy}
            onChange={(e) => setText(e.target.value)}
            onPaste={attachments ? (e) => {
              const files = Array.from(e.clipboardData?.files ?? []).filter((f) => f.type.startsWith("image/"));
              if (files.length === 0) return;
              e.preventDefault();
              addFiles(files);
            } : undefined}
            onKeyDown={(e) => {
              if (slash.onKeyDown(e)) return;
              // Durante una composición (IME: japonés, chino, acentos muertos…) Enter confirma el texto, no envía.
              if (e.key === "Enter" && !e.shiftKey && !e.nativeEvent.isComposing && e.keyCode !== 229) submit(e);
            }}
          />
          {attachments?.error && <p className="atc-attach-error" role="alert">{attachments.error}</p>}
          </div>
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
