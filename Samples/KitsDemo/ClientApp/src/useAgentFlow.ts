// The "Agentes" tab in background mode: every POST returns at once and everything that happens arrives through one long SSE
// per session. The kit's `useChat`/`ChatClient` are one-turn-per-POST, so this hook replaces them: it owns the EventSource,
// reduces the contract events (agentFlow.ts) and hands the thread back with the shape of `UseChat`, ready for `<ChatView>`.
import { useCallback, useEffect, useMemo, useReducer, useRef, useState } from "react";
import type { UseChat } from "@jlrozano/aitaskagent-chat";
import { t as tr } from "./i18n/index.ts";
import { apiFetch } from "./api.ts";
import { FLOW_EVENT_TYPES, agentFlowReducer, initialAgentFlow, isPrincipalQuestionCallId, parseFlowEvent, parseQuestionCallId, type AgentFlowState, type ServerState } from "./agentFlow.ts";

export type ConnectionState = "connecting" | "open" | "reconnecting";

/** Something to show next to the message box: an error of a POST (`{ code, message }` as the server sent it) or a local one. */
export interface FlowAlert {
  code: string;
  message: string;
  /** The text of the message that was not accepted, to offer sending it again (the kit's box is already empty). */
  retryText?: string;
  /** Sends again the answer of a question card that was not accepted (the card stays open; `flow.closing` is the usual case). */
  retry?: () => void;
}

export interface UseAgentFlow {
  /** The thread with the shape of the kit's `useChat`: pass it to `<ChatView chat={...}>`. */
  chat: UseChat;
  state: AgentFlowState;
  connection: ConnectionState;
  /** Server clock minus this clock, in ms (from the `Date` header of GET /state): elapsed times use the server's time. */
  clockSkewMs: number;
  alert: FlowAlert | null;
  dismissAlert(): void;
  /** `callId` of the question cards whose answer is on its way to the server: their controls are disabled meanwhile. */
  sending: ReadonlySet<string>;
  /** POST /cancel for the flow in progress or at rest; the end arrives through the stream. */
  cancelFlow(): Promise<void>;
  /**
   * The stop button of a process of the current flow: POST /processes/{processId}/cancel. Its end (`agent.completed` with
   * `cancelled`) arrives through the stream; a refusal (it had ended, the flow is closing) is an alert.
   */
  cancelProcess(flowId: string, processId: string): Promise<void>;
  /** `flowId|processId` of the processes whose stop was accepted (or is on its way): their button waits for the end. */
  stopping: ReadonlySet<string>;
}

const sessionUrl = (sid: string) => `/api/agents/sessions/${encodeURIComponent(sid)}`;
const RETRY_MS = 2000;

async function readError(r: Response): Promise<FlowAlert> {
  try {
    const body = (await r.json()) as { code?: unknown; message?: unknown };
    if (typeof body.message === "string") return { code: typeof body.code === "string" ? body.code : `http.${r.status}`, message: body.message };
  } catch {
    // not the contract's `{ code, message }`
  }
  return { code: `http.${r.status}`, message: tr("alert.http", { status: r.status }) };
}

// Stable identities: `ChatView` rebuilds the context of every renderer when one of these changes.
const noop = () => {};
const noopAsync = async () => {};
const never = () => false;
const NONE: ReadonlySet<string> = new Set();

const failed = (what: string, e: unknown): FlowAlert => ({ code: "client.failed", message: `${what}: ${e instanceof Error ? e.message : String(e)}` });

export function useAgentFlow({ sid, options }: { sid: string; /** `options` of POST /messages; they only count when the message starts a flow. */ options: Record<string, unknown> }): UseAgentFlow {
  const [state, dispatch] = useReducer(agentFlowReducer, sid, initialAgentFlow);
  const [connection, setConnection] = useState<ConnectionState>("connecting");
  const [clockSkewMs, setClockSkewMs] = useState(0);
  const [alert, setAlert] = useState<FlowAlert | null>(null);
  const sidRef = useRef(sid);
  sidRef.current = sid;
  const optionsRef = useRef(options);
  optionsRef.current = options;
  /** Answers on their way to the server: a second click on the same card must not post twice. */
  const answering = useRef(new Set<string>());
  const [sending, setSending] = useState<ReadonlySet<string>>(NONE);
  const [stopping, setStopping] = useState<ReadonlySet<string>>(NONE);
  /** The ref decides (a second click in the same tick sees it); the state is its copy for the view. */
  const hold = useCallback((callId: string, on: boolean) => {
    if (on) answering.current.add(callId);
    else answering.current.delete(callId);
    setSending(new Set(answering.current));
  }, []);

  useEffect(() => {
    dispatch({ type: "reset", sid });
    setAlert(null);
    answering.current.clear();
    setSending(NONE);
    setStopping(NONE);
    setConnection("connecting");
    let disposed = false;
    let source: EventSource | null = null;
    let timer: number | undefined;
    // Last seq delivered by THIS effect, for a manual reconnection (`?after=`); the reducer still drops duplicates by `seq`.
    let lastSeq = 0;
    let stateTimer: number | undefined;

    const onEvent = (m: MessageEvent<string>) => {
      const event = parseFlowEvent(m.data);
      if (!event) return;
      lastSeq = event.type === "log.truncated" ? event.firstSeq - 1 : Math.max(lastSeq, event.seq);
      dispatch({ type: "sse", sid, event });
      // The server restarted: what was painted is gone, and so is the contrast that was waiting; the state is read again.
      if (event.type === "log.truncated" && event.reason === "ahead") void readState();
      // The agents of the conversation and of the library are not in the log: after a command or a new agent they are read again.
      else if (event.type === "command.completed" || event.type === "agent.created") {
        window.clearTimeout(stateTimer);
        stateTimer = window.setTimeout(() => void readState(), 250);
      }
    };

    // On every (re)connection: the pending questions are contrasted with the server, not only deduced from the events.
    const readState = async () => {
      try {
        const sent = Date.now();
        const r = await apiFetch(`${sessionUrl(sid)}/state`);
        if (!r.ok || disposed) return;
        const serverDate = Date.parse(r.headers.get("Date") ?? "");
        // The header has one-second resolution: a difference inside it is not a skew.
        if (!Number.isNaN(serverDate)) {
          const skew = serverDate - (sent + Date.now()) / 2;
          setClockSkewMs(Math.abs(skew) < 2000 ? 0 : skew);
        }
        dispatch({ type: "server.state", sid, state: (await r.json()) as ServerState });
      } catch {
        // The stream is the source of truth; the contrast is retried on the next connection.
      }
    };

    const connect = () => {
      if (disposed) return;
      const es = new EventSource(`${sessionUrl(sid)}/events?after=${lastSeq}`);
      source = es;
      for (const type of FLOW_EVENT_TYPES) es.addEventListener(type, onEvent as EventListener);
      es.onopen = () => {
        setConnection("open");
        void readState();
      };
      es.onerror = () => {
        if (disposed) return;
        setConnection("reconnecting");
        // CONNECTING: the browser retries by itself with `Last-Event-ID`. CLOSED (an HTTP error): it gave up, so it is reopened here.
        if (es.readyState === EventSource.CLOSED) {
          es.close();
          timer = window.setTimeout(connect, RETRY_MS);
        }
      };
    };
    connect();

    return () => {
      disposed = true;
      source?.close();
      window.clearTimeout(timer);
      window.clearTimeout(stateTimer);
    };
  }, [sid]);

  const post = useCallback((at: string, path: string, body?: unknown) => apiFetch(`${sessionUrl(at)}/${path}`, { method: "POST", ...(body !== undefined ? { headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) } : {}) }), []);

  /** POST /messages; false when it was not accepted (the alert says why). The user message is NOT painted here: it arrives through the stream as `user.message`. */
  const postMessage = useCallback(
    async (t: string): Promise<boolean> => {
      const at = sidRef.current;
      try {
        const r = await post(at, "messages", { text: t, options: optionsRef.current });
        if (sidRef.current === at) setAlert(r.ok ? null : { ...(await readError(r)), retryText: t });
        return r.ok;
      } catch (e) {
        if (sidRef.current === at) setAlert({ ...failed(tr("alert.sendFailed"), e), retryText: t });
        return false;
      }
    },
    [post],
  );

  const send = useCallback<UseChat["send"]>(
    async (text) => {
      const t = text.trim();
      if (t) await postMessage(t);
    },
    [postMessage],
  );

  /**
   * The answer of a question card. To a subagent: POST /answers, and the card is marked as answered when the server accepts it
   * (or when `agent.answered` arrives). To the principal: a normal message (POST /messages); the server takes it as the answer
   * and the card closes when its `user.message` arrives, so it stays disabled from the click until then.
   */
  const answerAgain = useRef<UseChat["answerPart"]>(noopAsync);
  const answerPart = useCallback<UseChat["answerPart"]>(
    async (part, answer, summary) => {
      const callId = part.question.callId;
      const retry = () => void answerAgain.current(part, answer, summary);
      const text = (answer.text ?? summary).trim();
      if (!text || answering.current.has(callId)) return;
      if (isPrincipalQuestionCallId(callId)) {
        hold(callId, true);
        if (!(await postMessage(text))) hold(callId, false);
        return;
      }
      const ref = parseQuestionCallId(callId);
      if (!ref) return;
      const at = sidRef.current;
      hold(callId, true);
      try {
        const r = await post(at, "answers", { processId: ref.processId, questionId: ref.questionId, text });
        if (sidRef.current !== at) return;
        if (r.ok) {
          setAlert(null);
          dispatch({ type: "answer.accepted", sid: at, callId, text });
          return;
        }
        const error = await readError(r);
        // The question stopped waiting (answered elsewhere, timed out, flow ended): the card closes, nothing breaks.
        // Anything else (`flow.closing` while the coordinator closes the flow) leaves it open and enabled: it can be sent again.
        if (error.code === "question.notPending") {
          setAlert(error);
          dispatch({ type: "answer.rejected", sid: at, callId });
        } else setAlert({ ...error, retry });
      } catch (e) {
        if (sidRef.current === at) setAlert({ ...failed(tr("alert.answerFailed"), e), retry });
      } finally {
        hold(callId, false);
      }
    },
    [post, postMessage, hold],
  );
  answerAgain.current = answerPart;

  const stateRef = useRef(state);
  stateRef.current = state;
  const answer = useCallback<UseChat["answer"]>(
    async (partId, a, summary) => {
      const part = stateRef.current.chat.messages.flatMap((m) => m.parts).find((p) => p.id === partId);
      if (part && part.type === "question") await answerPart(part, a, summary);
    },
    [answerPart],
  );

  const cancelFlow = useCallback(async () => {
    const at = sidRef.current;
    try {
      const r = await post(at, "cancel");
      if (sidRef.current !== at) return;
      if (!r.ok) setAlert(await readError(r));
      else if (((await r.json()) as { cancelled?: boolean }).cancelled === false) setAlert({ code: "flow.notRunning", message: tr("alert.nothingToCancel") });
    } catch (e) {
      if (sidRef.current === at) setAlert(failed(tr("alert.cancelFailed"), e));
    }
  }, [post]);

  const cancelProcess = useCallback(
    async (flowId: string, processId: string) => {
      const at = sidRef.current;
      const key = `${flowId}|${processId}`;
      const mark = (on: boolean) =>
        setStopping((s) => {
          const next = new Set(s);
          if (on) next.add(key);
          else next.delete(key);
          return next;
        });
      mark(true);
      try {
        const r = await post(at, `processes/${encodeURIComponent(processId)}/cancel`);
        if (sidRef.current !== at) return;
        if (r.ok) {
          setAlert(null);
          return;
        }
        mark(false);
        const error = await readError(r);
        setAlert(error.code === "process.notFound" ? { ...error, message: tr("alert.processGone", { processId }) } : error);
      } catch (e) {
        if (sidRef.current === at) {
          mark(false);
          setAlert(failed(tr("alert.stopFailed", { processId }), e));
        }
      }
    },
    [post],
  );

  const dismissAlert = useCallback(() => setAlert(null), []);

  // What `ChatView` needs of `useChat`. Proposals, retry and the event hook have no meaning in this mode.
  const chat = useMemo<UseChat>(
    () => ({
      state: state.chat,
      setTransformEvent: noop,
      send,
      answer,
      answerPart,
      retry: noopAsync,
      canRetry: never,
      cancel: cancelFlow,
      applyProposal: noopAsync,
      discardProposal: noopAsync,
      reset: noop,
    }),
    [state.chat, send, answer, answerPart, cancelFlow],
  );

  return useMemo(() => ({ chat, state, connection, clockSkewMs, alert, dismissAlert, sending, cancelFlow, cancelProcess, stopping }), [chat, state, connection, clockSkewMs, alert, dismissAlert, sending, cancelFlow, cancelProcess, stopping]);
}
