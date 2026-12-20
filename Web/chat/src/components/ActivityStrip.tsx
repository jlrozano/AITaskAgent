import { useEffect, useMemo, useState } from "react";
import { defaultLabels, type Labels } from "../labels.ts";

/**
 * Estado de un elemento de la franja de actividad. `running`: trabajando; `queued`: espera turno; `waiting`: espera a otro
 * (p. ej. al coordinador); `attention`: espera al usuario (se resalta).
 */
export type ActivityStatus = "running" | "queued" | "waiting" | "attention";

/** Un elemento en curso (un subagente, un proceso, una tarea en segundo plano): una línea de la franja. */
export interface ActivityItem {
  /** Estable mientras el elemento vive: es la clave de la animación de entrada y salida. */
  id: string;
  /** Nombre corto, en negrita (p. ej. «writer»). */
  title: string;
  /** Etiqueta técnica en monoespaciada (p. ej. el id del proceso, «p-2»). */
  tag?: string;
  status: ActivityStatus;
  /** Texto corto de lo que hace o de lo que pregunta; se recorta con elipsis. */
  detail?: string;
  /** Inicio en epoch ms del reloj local: la franja muestra un cronómetro que avanza. */
  startedAt?: number;
  /** Tiempo fijo en ms que sustituye al cronómetro (p. ej. un flujo en pausa); gana a `startedAt`. */
  elapsedMs?: number;
  /** Texto del `title` (tooltip) de la línea; por defecto, título, etiqueta, estado y detalle. */
  tooltip?: string;
}

export interface ActivityStripProps {
  /** Lo que está en curso ahora. Un elemento que deja de venir sale con una animación corta; con la lista vacía la franja no ocupa espacio. */
  items: readonly ActivityItem[];
  /** Líneas visibles como máximo; con más, la lista se desplaza. Por defecto 3. */
  maxLines?: number;
  labels?: Partial<Labels>;
  className?: string;
}

/** Duración de la salida (coincide con la animación de `chat.css`). */
const EXIT_MS = 300;

interface Row {
  item: ActivityItem;
  /** Momento en que dejó de venir; 0 mientras sigue en la lista. */
  leftAt: number;
}

function prefersReducedMotion(): boolean {
  return typeof window !== "undefined" && typeof window.matchMedia === "function" && window.matchMedia("(prefers-reduced-motion: reduce)").matches;
}

/** Los elementos nuevos en su orden; los que dejan de venir se quedan donde estaban, marcados como salientes, hasta que acaba su salida. */
function merge(prev: Row[], items: readonly ActivityItem[], now: number, animate: boolean): Row[] {
  const out: Row[] = items.map((item) => ({ item, leftAt: 0 }));
  if (!animate) return out;
  const ids = new Set(items.map((i) => i.id));
  prev.forEach((r, index) => {
    if (ids.has(r.item.id)) return;
    out.splice(Math.min(index, out.length), 0, r.leftAt > 0 ? r : { ...r, leftAt: now });
  });
  return out;
}

/** «0:07», «12:05», «1:02:03». */
function clock(ms: number): string {
  const s = Math.floor(Math.max(0, ms) / 1000);
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  const ss = String(s % 60).padStart(2, "0");
  return h > 0 ? `${h}:${String(m).padStart(2, "0")}:${ss}` : `${m}:${ss}`;
}

/** El recuento con la función del anfitrión, o con la forma de uno o de varios. */
const count = (n: number, one: string, many: string, plural?: (n: number) => string) => (plural ? plural(n) : (n === 1 ? one : many).replace("{n}", String(n)));

/**
 * Franja de actividad en curso: una línea por elemento (punto de estado, nombre, etiqueta, estado, detalle y cronómetro), con
 * un alto máximo de `maxLines` líneas y desplazamiento si hay más. Genérica: el anfitrión decide qué es «actividad».
 * Un resumen («3 en curso · 1 espera tu respuesta») va en una región `role="status"` para los lectores de pantalla.
 */
export function ActivityStrip({ items, maxLines = 3, labels, className }: ActivityStripProps) {
  const l = useMemo<Labels>(() => ({ ...defaultLabels, ...labels }), [labels]);
  const animate = !prefersReducedMotion();
  const [rows, setRows] = useState<Row[]>(() => merge([], items, 0, false));
  const [seen, setSeen] = useState(items);
  if (items !== seen) {
    setSeen(items);
    setRows(merge(rows, items, Date.now(), animate));
  }

  // Quita los salientes cuando acaba su animación.
  useEffect(() => {
    const leaving = rows.filter((r) => r.leftAt > 0);
    if (leaving.length === 0) return undefined;
    const first = Math.min(...leaving.map((r) => r.leftAt));
    const timer = setTimeout(() => setRows((rs) => rs.filter((r) => r.leftAt === 0 || Date.now() - r.leftAt < EXIT_MS)), Math.max(0, first + EXIT_MS - Date.now()));
    return () => clearTimeout(timer);
  }, [rows]);

  // Un único reloj, y solo mientras algún cronómetro avanza.
  const ticking = rows.some((r) => r.leftAt === 0 && r.item.elapsedMs === undefined && r.item.startedAt !== undefined);
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (!ticking) return undefined;
    setNow(Date.now());
    const timer = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(timer);
  }, [ticking]);

  const statusText: Record<ActivityStatus, string> = { running: l.activityRunning, queued: l.activityQueued, waiting: l.activityWaiting, attention: l.activityAttention };
  const active = items.length;
  const attention = items.filter((i) => i.status === "attention").length;
  // Solo cambia con los recuentos (no con el cronómetro): el lector de pantalla no lo repite a cada segundo.
  const summary = active === 0 ? "" : [count(active, l.activityCountOne, l.activityCountMany, l.activityCount), attention > 0 ? count(attention, l.activityAttentionOne, l.activityAttentionMany, l.activityAttentionCount) : ""].filter(Boolean).join(" · ");
  const closing = rows.length > 0 && rows.every((r) => r.leftAt > 0);

  return (
    <>
      <span className="atc-sr" role="status" aria-live="polite" data-testid="atc-activity-status">{summary}</span>
      {rows.length > 0 && (
        <div className={className ? `atc-activity ${className}` : "atc-activity"} data-leaving={closing || undefined}>
          <ul className="atc-activity-list" aria-label={l.activity} style={{ maxHeight: `calc(${maxLines} * var(--atc-activity-row, 2em))` }}>
            {rows.map(({ item, leftAt }) => {
              const time = item.elapsedMs ?? (item.startedAt !== undefined ? now - item.startedAt : undefined);
              const state = statusText[item.status];
              return (
                <li
                  key={item.id}
                  className="atc-activity-item"
                  data-status={item.status}
                  data-leaving={leftAt > 0 || undefined}
                  aria-hidden={leftAt > 0 || undefined}
                  title={item.tooltip ?? [item.title, item.tag, state, item.detail].filter(Boolean).join(" · ")}
                >
                  <span className="atc-activity-dot" aria-hidden="true" />
                  <span className="atc-activity-title">{item.title}</span>
                  {item.tag && <span className="atc-activity-tag">{item.tag}</span>}
                  <span className={item.status === "running" ? "atc-sr" : "atc-activity-state"}>{state}</span>
                  {item.detail && <span className="atc-activity-detail">{item.detail}</span>}
                  {time !== undefined && <span className="atc-activity-time">{clock(time)}</span>}
                </li>
              );
            })}
          </ul>
        </div>
      )}
    </>
  );
}
