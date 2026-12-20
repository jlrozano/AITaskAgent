// Cliente de chat-protocol/1: POST + flujo SSE, reanudación simple y cancelación. Sin estado de interfaz.
//
// Transporte:
//   POST {baseUrl}/messages               cuerpo MessageRequest | AnswerRequest → 200 text/event-stream
//   POST {baseUrl}/cancel                 cuerpo CancelRequest                  → 202
//   GET  {baseUrl}/turns/{turnId}/events  con `Last-Event-ID: <turnId>:<seq>`   → reanuda (opcional en el servidor)
import { isServerEvent, type AnswerRequest, type CancelRequest, type MessageRequest, type ServerEvent } from "./protocol.ts";
import { defaultLabels, fmt, type Labels } from "./labels.ts";
import { parseSse } from "./sse.ts";
import { applyTransform, type TransformEvent } from "./transform.ts";

export interface ChatClientOptions {
  /** URL base sin barra final, p. ej. `/api/assistant/sessions/s1`. */
  baseUrl: string;
  /** Cabeceras fijas (autenticación del anfitrión). */
  headers?: Record<string, string>;
  fetch?: typeof fetch;
  /**
   * Reintentos de reanudación SEGUIDOS si el flujo se corta antes de `done` (por defecto 5). Una reanudación que trae
   * eventos nuevos vuelve a poner la cuenta a cero: un turno largo puede sobrevivir a varios cortes espaciados.
   */
  maxReconnects?: number;
  /** Espera antes del primer reintento (por defecto 300 ms); se dobla en cada reintento seguido, hasta 5 s. */
  reconnectDelayMs?: number;
  /** Tras pedir la cancelación se espera el `done` del servidor; pasado este plazo se aborta la lectura (por defecto 2000 ms). */
  cancelGraceMs?: number;
  /** Hook previo a la entrega de cada evento del servidor (también los reanudados); ver `TransformEvent`. */
  transformEvent?: TransformEvent;
  /**
   * Textos que escribe el cliente (`clientBusy`, `clientConnectionLost`, `clientHttpError`, `clientHttpErrorBody`), en español
   * por defecto. Admite el juego entero de `labels` de la vista: solo usa esas claves. Para cambiarlos después, `setLabels`.
   */
  labels?: Partial<Labels>;
}

/** Tope de la espera entre reintentos de reanudación. */
const MAX_RECONNECT_DELAY_MS = 5000;

export class ChatClient {
  private readonly o: ChatClientOptions & { maxReconnects: number; reconnectDelayMs: number; cancelGraceMs: number };
  private controller: AbortController | null = null;
  private turnId: string | undefined;
  private labels: Partial<Labels> | undefined;

  constructor(options: ChatClientOptions) {
    this.o = { maxReconnects: 5, reconnectDelayMs: 300, cancelGraceMs: 2000, ...options };
    this.labels = options.labels;
  }

  /** Sustituye los textos del cliente (p. ej. al cambiar de idioma); `undefined` vuelve a los de por defecto. Vale desde el siguiente texto que escriba. */
  setLabels(labels: Partial<Labels> | undefined): void {
    this.labels = labels;
  }

  private text(key: "clientBusy" | "clientConnectionLost" | "clientHttpError" | "clientHttpErrorBody"): string {
    return this.labels?.[key] ?? defaultLabels[key];
  }

  private get f(): typeof fetch {
    return this.o.fetch ?? globalThis.fetch.bind(globalThis);
  }

  get busy(): boolean {
    return this.controller !== null;
  }

  /**
   * Envía un mensaje o una respuesta y entrega cada evento a `onEvent` hasta `done`. Si el flujo se corta sin `done`,
   * intenta reanudar; si no puede, entrega un `error` (`connection.lost`) y un `done` sintéticos, de modo que el
   * consumidor siempre ve el cierre del turno. No lanza por fallos de red. El cliente queda libre (`busy` falso) en cuanto
   * entrega `done`, antes de llamar a `onEvent`: el consumidor puede abrir el turno siguiente al recibirlo aunque el servidor
   * no haya cerrado aún la conexión (la lectura se corta ahí).
   */
  async send(request: MessageRequest | AnswerRequest, onEvent: (e: ServerEvent) => void, sendOptions: { transformEvent?: TransformEvent } = {}): Promise<void> {
    if (this.controller) throw new Error(this.text("clientBusy"));
    // El hook de la llamada gana al del constructor. Solo se aplica a eventos del servidor, no a los sintéticos del cliente.
    const hook = sendOptions.transformEvent ?? this.o.transformEvent;
    const controller = (this.controller = new AbortController());
    this.turnId = undefined;
    let lastSeq = -1;
    let finished = false;
    /** Suelta el turno (solo si sigue siendo este: `abort()` o un turno nuevo pueden haberlo soltado ya). */
    const release = () => {
      if (this.controller === controller) this.controller = null;
    };
    // `seq`, `turnId` y `done` se siguen sobre el evento ORIGINAL; el hook solo decide qué ve el consumidor.
    const deliver = (e: ServerEvent, synthetic = false) => {
      if (finished || e.seq <= lastSeq) return; // duplicado tras reanudar, o resto tras `done`
      lastSeq = e.seq;
      if (this.controller === controller) this.turnId = e.turnId;
      if (e.type === "done") {
        finished = true;
        release(); // libre antes de avisar: quien reciba `done` puede enviar el turno siguiente
      }
      const out = synthetic ? e : applyTransform(hook, e);
      if (out) onEvent(out);
    };
    const deliverSynthetic = (e: ServerEvent) => deliver(e, true);
    const pump = async (res: Response): Promise<void> => {
      if (!res.ok || !res.body) throw new HttpError(res.status, await safeText(res));
      for await (const ev of parseSse(res.body, controller.signal)) {
        // Eventos de tipo desconocido o no JSON: se ignoran (compatibilidad hacia delante, §8.19).
        if (isServerEvent(ev.data)) deliver(ev.data);
        if (finished) break; // `done` cierra el turno: no se espera a que el servidor cierre la conexión
      }
    };
    try {
      let attempt = 0;
      let resume = false;
      while (!finished) {
        const seqBefore = lastSeq;
        try {
          const res = resume
            ? await this.f(`${this.o.baseUrl}/turns/${encodeURIComponent(this.turnId ?? "")}/events`, { headers: { Accept: "text/event-stream", "Last-Event-ID": `${this.turnId}:${lastSeq}`, ...this.o.headers }, signal: controller.signal })
            : await this.f(`${this.o.baseUrl}/messages`, { method: "POST", headers: { "Content-Type": "application/json", Accept: "text/event-stream", ...this.o.headers }, body: JSON.stringify(request), signal: controller.signal });
          await pump(res);
          if (!finished) throw new Error("The stream ended without `done`.");
        } catch (e) {
          if (controller.signal.aborted) throw e;
          // Un tramo que trajo eventos nuevos demuestra que la reanudación funciona: la cuenta de cortes seguidos vuelve a cero.
          if (lastSeq > seqBefore) attempt = 0;
          const retriable = !(e instanceof HttpError) || e.status >= 500;
          // Sin turnId no hay nada que reanudar (y reenviar el POST duplicaría el mensaje).
          if (finished || !retriable || this.turnId === undefined || attempt >= this.o.maxReconnects) {
            this.fail(e, lastSeq, deliverSynthetic);
            break;
          }
          attempt++;
          resume = true;
          // Espera exponencial con tope: 300, 600, 1200, 2400, 4800 ms con los valores por defecto (unos 9 s en total).
          await delay(Math.min(this.o.reconnectDelayMs * 2 ** (attempt - 1), MAX_RECONNECT_DELAY_MS), controller.signal);
        }
      }
    } catch {
      // Aborto (cancelación sin respuesta del servidor): se cierra el turno como cancelado.
      if (!finished) deliverSynthetic({ type: "done", turnId: this.turnId ?? "t0", seq: lastSeq + 1, reason: "cancelled" });
    } finally {
      release();
    }
  }

  /** Pide la cancelación al servidor; el `done {reason: "cancelled"}` llega por el flujo abierto. */
  async cancel(sessionId?: string): Promise<void> {
    const controller = this.controller;
    if (!controller) return;
    const body: CancelRequest = { type: "cancel", ...(sessionId ? { sessionId } : {}), ...(this.turnId ? { turnId: this.turnId } : {}) };
    const timer = setTimeout(() => controller.abort(), this.o.cancelGraceMs);
    controller.signal.addEventListener("abort", () => clearTimeout(timer), { once: true });
    try {
      await this.f(`${this.o.baseUrl}/cancel`, { method: "POST", headers: { "Content-Type": "application/json", ...this.o.headers }, body: JSON.stringify(body) });
    } catch {
      controller.abort(); // sin servidor al que pedírselo: se corta aquí
    }
  }

  /** Corta la lectura sin avisar al servidor (cierre de la vista, `reset`) y suelta el turno en el acto: se puede enviar otro enseguida. */
  abort(): void {
    const controller = this.controller;
    this.controller = null;
    controller?.abort();
  }

  private fail(e: unknown, lastSeq: number, deliver: (e: ServerEvent) => void): void {
    const turnId = this.turnId ?? "t0";
    const http = e instanceof HttpError;
    deliver({
      type: "error",
      turnId,
      seq: lastSeq + 1,
      code: http ? `http.${e.status}` : "connection.lost",
      message: http ? fmt(this.text(e.body ? "clientHttpErrorBody" : "clientHttpError"), { status: e.status, body: e.body }) : this.text("clientConnectionLost"),
      retryable: !http || e.status >= 500,
    });
    deliver({ type: "done", turnId, seq: lastSeq + 2, reason: "error" });
  }
}

class HttpError extends Error {
  readonly status: number;
  readonly body: string;
  constructor(status: number, body: string) {
    super(`HTTP ${status}`);
    this.status = status;
    this.body = body;
  }
}

async function safeText(res: Response): Promise<string> {
  try {
    return (await res.text()).slice(0, 300);
  } catch {
    return "";
  }
}

function delay(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    const t = setTimeout(resolve, ms);
    signal.addEventListener("abort", () => {
      clearTimeout(t);
      reject(new DOMException("Cancelado", "AbortError"));
    }, { once: true });
  });
}
