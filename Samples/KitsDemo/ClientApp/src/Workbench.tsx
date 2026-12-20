import { useCallback, useEffect, useRef, useState, type KeyboardEvent, type PointerEvent, type ReactNode } from "react";
import { IconPanelClose, IconPanelOpen } from "./icons.tsx";
import { useT } from "./i18n/react.tsx";

const MIN_SIDE = 280;
/** The main area never gets narrower than this when the side panel is dragged. */
const MIN_MAIN = 420;

function read(key: string): string | null {
  try {
    return localStorage.getItem(key);
  } catch {
    return null;
  }
}
function write(key: string, value: string | null) {
  try {
    if (value === null) localStorage.removeItem(key);
    else localStorage.setItem(key, value);
  } catch {
    // storage unavailable: the layout just is not remembered
  }
}

/** Wide screens get a wider panel, up to a point: a quarter of the window between 360 and 640 px. */
const defaultWidth = () => Math.round(Math.min(640, Math.max(360, window.innerWidth * 0.26)));

interface WorkbenchProps {
  /** Key of the remembered layout (`kitsdemo.ui.<id>.*`). */
  id: string;
  title: string;
  /** Next to the title of the side panel (a status, a count…). */
  titleExtra?: ReactNode;
  /** Content of the side panel; it scrolls inside. */
  side: ReactNode;
  children: ReactNode;
  /** A new value unfolds the side panel (something in the main area asked to show its detail there). */
  reveal?: number | undefined;
}

/**
 * The whole area under the app bar: the main content takes what is left and a side panel that can be dragged (or moved with
 * the arrow keys on the separator), reset with a double click, and folded away to a rail.
 */
export function Workbench({ id, title, titleExtra, side, children, reveal }: WorkbenchProps) {
  const { t } = useT();
  const widthKey = `kitsdemo.ui.${id}.width`;
  const foldKey = `kitsdemo.ui.${id}.folded`;
  const [width, setWidth] = useState<number>(() => {
    const n = Number(read(widthKey));
    return Number.isFinite(n) && n >= MIN_SIDE ? n : defaultWidth();
  });
  const [folded, setFolded] = useState(() => read(foldKey) === "1");
  const root = useRef<HTMLDivElement>(null);
  const dragging = useRef(false);

  const clamp = useCallback((w: number) => {
    const total = root.current?.getBoundingClientRect().width ?? window.innerWidth;
    return Math.round(Math.max(MIN_SIDE, Math.min(w, total - MIN_MAIN)));
  }, []);
  const commit = (w: number) => {
    const next = clamp(w);
    setWidth(next);
    write(widthKey, String(next));
  };
  const fold = (on: boolean) => {
    setFolded(on);
    write(foldKey, on ? "1" : null);
  };

  useEffect(() => {
    if (reveal === undefined) return;
    setFolded(false);
    write(foldKey, null);
  }, [reveal, foldKey]);

  // A narrower window can leave a remembered width too big: it is pulled back without forgetting it.
  const [shown, setShown] = useState(width);
  useEffect(() => {
    const fit = () => setShown(clamp(width));
    fit();
    window.addEventListener("resize", fit);
    return () => window.removeEventListener("resize", fit);
  }, [width, clamp]);

  const onDown = (e: PointerEvent<HTMLDivElement>) => {
    dragging.current = true;
    e.currentTarget.setPointerCapture(e.pointerId);
    e.preventDefault();
  };
  const onMove = (e: PointerEvent<HTMLDivElement>) => {
    if (!dragging.current || !root.current) return;
    setWidth(clamp(root.current.getBoundingClientRect().right - e.clientX));
  };
  const onUp = (e: PointerEvent<HTMLDivElement>) => {
    if (!dragging.current) return;
    dragging.current = false;
    e.currentTarget.releasePointerCapture(e.pointerId);
    write(widthKey, String(width));
  };
  const onKey = (e: KeyboardEvent<HTMLDivElement>) => {
    const step = e.shiftKey ? 64 : 16;
    if (e.key === "ArrowLeft") commit(shown + step);
    else if (e.key === "ArrowRight") commit(shown - step);
    else if (e.key === "Home") commit(MIN_SIDE);
    else if (e.key === "End") commit(9999);
    else return;
    e.preventDefault();
  };

  return (
    <div className="wb" ref={root} data-folded={folded || undefined} style={{ "--wb-side": `${shown}px` } as React.CSSProperties}>
      <div className="wb-main">{children}</div>
      {folded ? (
        <button type="button" className="wb-rail" onClick={() => fold(false)} aria-label={t("wb.show", { title })} title={t("wb.show", { title })}>
          <IconPanelOpen />
          <span>{title}</span>
        </button>
      ) : (
        <>
          <div
            className="wb-split"
            role="separator"
            aria-orientation="vertical"
            aria-label={t("wb.width", { title })}
            aria-valuenow={shown}
            aria-valuemin={MIN_SIDE}
            tabIndex={0}
            title={t("wb.dragHint")}
            onPointerDown={onDown}
            onPointerMove={onMove}
            onPointerUp={onUp}
            onPointerCancel={onUp}
            onKeyDown={onKey}
            onDoubleClick={() => {
              write(widthKey, null);
              setWidth(defaultWidth());
            }}
          />
          <aside className="wb-side" aria-label={title}>
            <div className="wb-side__head">
              <h2>{title}</h2>
              {titleExtra}
              <button type="button" className="kd-icon-btn" onClick={() => fold(true)} aria-label={t("wb.hide", { title })} title={t("wb.hide", { title })}>
                <IconPanelClose />
              </button>
            </div>
            <div className="wb-side__body">{side}</div>
          </aside>
        </>
      )}
    </div>
  );
}
