// Hook de estado del chat: une ChatClient, el reductor y el HostAdapter. Un turno a la vez.
import { useCallback, useEffect, useMemo, useReducer, useRef } from "react";
import type { ChatClient } from "./client.ts";
import type { HostAdapter } from "./host.ts";
import type { AnswerRequest, MessageRequest } from "./protocol.ts";
import { chatReducer, initialState, type ChatState, type ProposalPart, type QuestionPart } from "./state.ts";
import type { TransformEvent } from "./transform.ts";

export interface UseChatOptions {
  client: ChatClient;
  host?: HostAdapter;
  sessionId?: string;
  /** Tarea o modo opcional para `MessageRequest.task`. */
  task?: string;
  /** Opciones libres que se reenvían en `MessageRequest.options` / `AnswerRequest.options` (rol, modelo…). */
  options?: Record<string, unknown>;
  /** Hook previo al reductor para cada evento del servidor (ver `TransformEvent`). Gana al del `ChatClient`. */
  transformEvent?: TransformEvent;
}

export interface UseChat {
  state: ChatState;
  /** Sustituye el hook `transformEvent` de las opciones (lo usa la prop `transformEvent` de `ChatView`); `undefined` vuelve al de las opciones. */
  setTransformEvent(hook: TransformEvent | undefined): void;
  /**
   * Abre un turno con `text`. Un solo turno a la vez: con otro en vuelo (también mientras se lee al anfitrión) no hace nada.
   * No rechaza: si el anfitrión o el cliente lanzan, el turno se cierra con un `error` reintentable (`client.failed`).
   * Lo mismo vale para `answer` y `retry`.
   */
  send(text: string): Promise<void>;
  answer(partId: string, answer: Pick<AnswerRequest, "approved" | "answers" | "text" | "comment" | "items">, summary: string): Promise<void>;
  /**
   * Como `answer`, con la parte a mano: sirve para una pregunta que no está en el estado del hook (la conversación guardada que el anfitrión
   * pasa en `ChatView.messages`, p. ej. un formulario `final` de un turno anterior). Un formulario `final` no se marca como respondido entero.
   */
  answerPart(part: QuestionPart, answer: Pick<AnswerRequest, "approved" | "answers" | "text" | "comment" | "items">, summary: string): Promise<void>;
  /**
   * Reenvía como TURNO NUEVO el texto que originó el turno `messageId` (que debe cumplir `canRetry`): el del mensaje de usuario
   * o, si el turno fallido era la respuesta a una pregunta, esa respuesta (el `summary` de `answer`) como mensaje normal.
   * No duplica el mensaje del usuario: el turno fallido se queda en el hilo como historia y la respuesta nueva se añade tras él.
   * `sessionId`, `task` y `options` son los actuales del hook; el documento y el contexto se vuelven a leer del anfitrión.
   */
  retry(messageId: string): Promise<void>;
  /** Verdadero solo si `messageId` es el ÚLTIMO mensaje de la conversación, trae un error `retryable` y no hay un turno en curso. */
  canRetry(messageId: string): boolean;
  cancel(): Promise<void>;
  applyProposal(partId: string): Promise<void>;
  discardProposal(partId: string): Promise<void>;
  /** Vacía la conversación y corta el turno en curso, si lo hay (`client.abort()`, sin avisar al servidor). */
  reset(): void;
}

let counter = 0;
const nextId = (p: string) => `${p}${++counter}`;

/** Lo que no vuelve a leerse del anfitrión al abrir el turno: el resto de la petición. */
type RequestBody = Omit<MessageRequest, "document" | "context"> | Omit<AnswerRequest, "document" | "context">;

/**
 * Texto que reenvía «Reintentar» para el mensaje `messageId` si este es reintentable (último mensaje, del asistente, con un
 * error `retryable`); si no, `undefined`. Hacia atrás desde él, saltando turnos fallidos (reintentos previos), el primero de:
 * el texto de un mensaje del usuario o la respuesta ya dada a una pregunta (`answered`) del asistente. Si el turno fallido
 * abría la respuesta a una pregunta, se reenvía esa respuesta como mensaje normal, no el mensaje que originó la pregunta.
 */
function retryText(messages: ChatState["messages"], messageId: string): string | undefined {
  const i = messages.length - 1;
  const m = messages[i];
  if (!m || m.id !== messageId || m.role !== "assistant" || !m.parts.some((p) => p.type === "error" && p.retryable)) return undefined;
  for (let k = i - 1; k >= 0; k--) {
    const prev = messages[k]!;
    if (prev.role === "user") {
      const text = prev.parts.find((p) => p.type === "text");
      return text && text.type === "text" && text.text.trim() ? text.text : undefined;
    }
    const answered = prev.parts.filter((p): p is QuestionPart => p.type === "question" && p.answered !== undefined).at(-1);
    if (answered) return answered.answered!.trim() ? answered.answered : undefined;
  }
  return undefined;
}

export function useChat({ client, host, sessionId, task, options, transformEvent }: UseChatOptions): UseChat {
  const [state, dispatch] = useReducer(chatReducer, initialState);
  const optionHook = useRef(transformEvent);
  optionHook.current = transformEvent;
  const overrideHook = useRef<TransformEvent | undefined>(undefined);
  const setTransformEvent = useCallback((hook: TransformEvent | undefined) => {
    overrideHook.current = hook;
  }, []);
  const stateRef = useRef(state);
  stateRef.current = state;
  const hostRef = useRef(host);
  hostRef.current = host;
  /**
   * Turno en vuelo, desde la llamada (`send`, `answer`, `retry`) hasta que `client.send` termina. `busy` solo se ve tras
   * leer al anfitrión y volver a pintar: sin esto, un doble envío o un doble clic abrirían dos turnos. `reset` lo suelta.
   */
  const inFlight = useRef<symbol | null>(null);

  useEffect(() => () => client.abort(), [client]);

  /**
   * Abre un turno con la petición `body` (más el documento y el contexto que se leen ahora del anfitrión) y lo lleva hasta el
   * final. Nunca rechaza: si el anfitrión o el cliente fallan, el turno se cierra con un `error` reintentable en vez de
   * quedarse «en curso». Los eventos van al mensaje de ESTE turno (no al último), así que tras `reset` se descartan.
   */
  const run = useCallback(
    async (token: symbol, body: () => RequestBody) => {
      const current = () => inFlight.current === token;
      let id: string | undefined;
      let closed = false;
      const fail = (e: unknown) => {
        console.warn("[chat] el turno falló fuera del protocolo; se cierra con un error.", e);
        if (id === undefined) {
          id = nextId("a");
          dispatch({ type: "assistant.begin", id });
        }
        const turnId = "local";
        const message = e instanceof Error ? e.message : String(e);
        dispatch({ type: "event", messageId: id, event: { type: "error", turnId, seq: 0, code: "client.failed", message, retryable: true } });
        dispatch({ type: "event", messageId: id, event: { type: "done", turnId, seq: 1, reason: "error" } });
      };
      try {
        const h = hostRef.current;
        let document: unknown;
        let context: Record<string, unknown> | undefined;
        try {
          [document, context] = await Promise.all([h?.readDocument?.(), h?.readContext?.()]);
        } catch (e) {
          if (current()) fail(e);
          return;
        }
        if (!current()) return; // `reset` mientras se leía al anfitrión
        const request = { ...body(), ...(document !== undefined ? { document } : {}), ...(context ? { context } : {}) } as MessageRequest | AnswerRequest;
        const turn = nextId("a");
        id = turn;
        dispatch({ type: "assistant.begin", id: turn });
        try {
          hostRef.current?.setEditingLocked(true);
          const hook = overrideHook.current ?? optionHook.current;
          await client.send(
            request,
            (event) => {
              if (event.type === "done") closed = true;
              dispatch({ type: "event", event, messageId: turn });
            },
            hook ? { transformEvent: hook } : {},
          );
        } catch (e) {
          if (!closed && current()) fail(e);
        } finally {
          // Sin otro turno en vuelo (este, o ninguno tras `reset`): se desbloquea la edición.
          if (current() || inFlight.current === null) hostRef.current?.setEditingLocked(false);
        }
      } catch (e) {
        // El propio anfitrión falló al desbloquear la edición: aviso, sin romper al llamante.
        console.warn("[chat] el anfitrión falló en setEditingLocked.", e);
      } finally {
        if (current()) inFlight.current = null;
      }
    },
    [client],
  );

  /** Reserva el único turno en vuelo; `null` si ya hay uno (o el estado está ocupado). */
  const claim = (): symbol | null => {
    if (inFlight.current !== null || stateRef.current.busy) return null;
    const token = Symbol("turn");
    inFlight.current = token;
    return token;
  };

  /** Cuerpo de un mensaje con los `sessionId`, `task` y `options` actuales. */
  const message = useCallback(
    (t: string): RequestBody => ({ type: "message", text: t, ...(sessionId ? { sessionId } : {}), ...(task ? { task } : {}), ...(options ? { options } : {}) }),
    [sessionId, task, options],
  );

  const send = useCallback(
    async (text: string) => {
      const t = text.trim();
      if (!t) return;
      const token = claim();
      if (!token) return;
      dispatch({ type: "user", id: nextId("u"), text: t });
      await run(token, () => message(t));
    },
    [run, message],
  );

  // Lee el estado del último render (`stateRef`): estable entre renders, para no invalidar el contexto de los renderizadores a cada token.
  const canRetry = useCallback((messageId: string) => !stateRef.current.busy && retryText(stateRef.current.messages, messageId) !== undefined, []);

  const retry = useCallback(
    async (messageId: string) => {
      const t = retryText(stateRef.current.messages, messageId);
      if (t === undefined) return;
      const token = claim();
      if (!token) return;
      await run(token, () => message(t));
    },
    [run, message],
  );

  const answerPart = useCallback<UseChat["answerPart"]>(
    async (part, a, summary) => {
      const token = claim();
      if (!token) return;
      if (part.question.final !== true) dispatch({ type: "question.answered", partId: part.id, answer: summary });
      // La respuesta abre un turno nuevo: el servidor necesita el documento vivo igual que con un mensaje.
      await run(token, () => ({ type: "answer", callId: part.question.callId, ...(sessionId ? { sessionId } : {}), ...a, ...(options ? { options } : {}) }));
    },
    [run, sessionId, options],
  );

  const answer = useCallback<UseChat["answer"]>(
    async (partId, a, summary) => {
      const part = stateRef.current.messages.flatMap((m) => m.parts).find((p) => p.id === partId);
      if (!part || part.type !== "question") return;
      await answerPart(part, a, summary);
    },
    [answerPart],
  );

  const findProposal = (partId: string): ProposalPart | undefined => {
    const p = stateRef.current.messages.flatMap((m) => m.parts).find((x) => x.id === partId);
    return p && p.type === "proposal" ? p : undefined;
  };

  const applyProposal = useCallback(async (partId: string) => {
    const part = findProposal(partId);
    const h = hostRef.current;
    if (!part || !h || part.status !== "pending") return;
    dispatch({ type: "proposal.status", partId, status: "applying" });
    try {
      const r = await h.applyProposal(part.proposal);
      dispatch({ type: "proposal.status", partId, status: r.outcome, ...("message" in r && r.message ? { message: r.message } : {}) });
    } catch (e) {
      dispatch({ type: "proposal.status", partId, status: "failed", message: e instanceof Error ? e.message : String(e) });
    }
  }, []);

  const discardProposal = useCallback(async (partId: string) => {
    const part = findProposal(partId);
    if (!part || part.status !== "pending") return;
    dispatch({ type: "proposal.status", partId, status: "discarded" });
    try {
      await hostRef.current?.discardProposal?.(part.proposal);
    } catch (e) {
      console.warn("[chat] el anfitrión falló al descartar la propuesta.", e);
    }
  }, []);

  const cancel = useCallback(() => client.cancel(sessionId), [client, sessionId]);
  // Empezar de cero corta también el turno en curso (sin avisar al servidor, como al cerrar la vista): sus eventos ya no
  // tienen mensaje al que ir, y el turno en vuelo se suelta para poder enviar enseguida.
  const reset = useCallback(() => {
    inFlight.current = null;
    client.abort();
    dispatch({ type: "reset" });
  }, [client]);

  return useMemo(() => ({ state, setTransformEvent, send, answer, answerPart, retry, canRetry, cancel, applyProposal, discardProposal, reset }), [state, setTransformEvent, send, answer, answerPart, retry, canRetry, cancel, applyProposal, discardProposal, reset]);
}
