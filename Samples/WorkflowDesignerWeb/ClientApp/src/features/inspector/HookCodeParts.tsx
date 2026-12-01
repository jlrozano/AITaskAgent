// Piezas del diálogo de código de hooks y validadores (HookCodeDialog.tsx): por qué el editor está bloqueado y qué lo desbloquea, la ayuda
// acoplada a la derecha (se recuerda si se ocultó) y «Comprobar» (compila sin guardar, automático 1 s después de dejar de escribir).
import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react';
import { ApiError } from '../../api/client';
import type { CodeCheckDiagnosticDto, CodeCheckRequest, StepCodeCheckRequest } from '../../api/types';
import { revealLine, type CodeDiagnostic } from '../../shared/code';
import { Button } from '../../shared/ui';
import { errorMessage, useApi } from '../../state';
import { HookHelp } from './HookHelp';

// ── Marco común del diálogo ─────────────────────────────────────────────────────────────────────────────────────────────

/** Marco común: aviso de bloqueo arriba, el código a la izquierda y la ayuda acoplada a la derecha. */
export function CodeDialogLayout({ help, top, children }: { help: ReturnType<typeof useDockedHelp>; top: ReactNode; children: ReactNode }) {
  return (
    <div className={['hook-code', help.open ? 'hook-code--help' : ''].filter(Boolean).join(' ')} onKeyDown={help.onKeyDown}>
      <div className="hook-code__main">
        {top}
        {children}
      </div>
      {help.panel}
    </div>
  );
}

/** Lleva el cursor del editor que hay dentro de `box` a una línea (y columna). */
export function useReveal(box: React.RefObject<HTMLDivElement | null>) {
  return useCallback(
    (line: number, column?: number, focus = true) => {
      revealLine(box.current?.querySelector<HTMLElement>('.code-editor') ?? null, line, { focus, ...(column ? { column } : {}) });
    },
    [box],
  );
}

/** Las marcas del editor: las de «Comprobar» si ya se comprobó este texto; si no, las conocidas del texto guardado. */
export function editorMarkers(checked: CodeDiagnostic[], fallback: CodeDiagnostic[], usedCheck: boolean): CodeDiagnostic[] {
  return usedCheck ? checked : fallback;
}

// ── Bloqueo ─────────────────────────────────────────────────────────────────────────────────────────────────────────────

/** Por qué no se puede editar el código del diálogo; null = se puede. */
export type CodeLock = { kind: 'noPackage' } | { kind: 'readOnly'; lockedBy?: string } | { kind: 'untrusted' } | null;

/**
 * El bloqueo del editor: sin paquete abierto no hay dónde guardar; uno de solo lectura lo tiene abierto otro proceso; y el C# de un paquete que
 * no es de confianza no se edita hasta confiar en él (su código corre en el proceso del host, §15.5). JavaScript no pide confianza.
 */
export function codeLockOf(current: { readOnly: boolean; lockedBy?: string } | null, language: 'csharp' | 'javascript', trusted: boolean): CodeLock {
  if (!current) return { kind: 'noPackage' };
  if (current.readOnly) return { kind: 'readOnly', ...(current.lockedBy ? { lockedBy: current.lockedBy } : {}) };
  if (language === 'csharp' && !trusted) return { kind: 'untrusted' };
  return null;
}

/** El aviso visible de un editor bloqueado: el motivo y lo que lo desbloquea. Nunca un bloqueo mudo. */
export function CodeLockNotice({ lock, where, onTrust }: { lock: CodeLock; where: ReactNode; onTrust?: () => void }) {
  if (!lock) return null;
  let text: ReactNode;
  let action: ReactNode = null;
  switch (lock.kind) {
    case 'noPackage':
      text = (
        <>
          <strong>No hay ningún paquete abierto:</strong> el código vive en {where} de un paquete. Abre o crea un paquete en el selector de la barra
          superior y vuelve a abrir este diálogo.
        </>
      );
      break;
    case 'readOnly':
      text = (
        <>
          <strong>El paquete está abierto en solo lectura</strong>
          {lock.lockedBy ? ` (lo tiene abierto ${lock.lockedBy})` : ' (lo tiene abierto otro proceso)'}: el código se ve pero no se puede cambiar ni
          guardar. Ciérralo en el otro proceso y vuelve a abrir el paquete.
        </>
      );
      break;
    case 'untrusted':
      text = (
        <>
          <strong>Este paquete no es de confianza:</strong> su C# se ejecuta en el proceso del diseñador, así que no se edita hasta revisarlo y confiar
          en él.
        </>
      );
      action = onTrust ? (
        <Button size="sm" variant="primary" onClick={onTrust}>
          Confiar…
        </Button>
      ) : null;
      break;
  }
  return (
    <div className="hook-code__lock" role="alert" data-lock={lock.kind}>
      <p>{text}</p>
      {action}
    </div>
  );
}

// ── Ayuda acoplada ──────────────────────────────────────────────────────────────────────────────────────────────────────

const HELP_KEY = 'wd.hookCode.help';

function readHelpOpen(): boolean {
  try {
    return window.localStorage.getItem(HELP_KEY) !== '0';
  } catch {
    return true;
  }
}

function writeHelpOpen(open: boolean): void {
  try {
    window.localStorage.setItem(HELP_KEY, open ? '1' : '0');
  } catch {
    // Sin almacenamiento (privado, bloqueado): solo no se recuerda.
  }
}

/**
 * La ayuda a la derecha del editor, visible por defecto. «Ayuda» la muestra u oculta (y se recuerda); F1 la muestra y le da el foco para leerla
 * con el teclado (Escape vuelve al editor o cierra el diálogo, como siempre).
 */
export function useDockedHelp(topic: string) {
  const [open, setOpen] = useState(readHelpOpen);
  const pane = useRef<HTMLElement | null>(null);
  const [focusPending, setFocusPending] = useState(false);
  const toggle = useCallback(() => {
    setOpen((v) => {
      writeHelpOpen(!v);
      return !v;
    });
  }, []);
  useEffect(() => {
    if (!focusPending || !open) return;
    pane.current?.focus();
    setFocusPending(false);
  }, [focusPending, open]);
  const onKeyDown = (e: React.KeyboardEvent) => {
    if (e.key !== 'F1') return;
    e.preventDefault();
    if (!open) {
      writeHelpOpen(true);
      setOpen(true);
    }
    setFocusPending(true);
  };
  const button = (
    <Button size="sm" variant="ghost" aria-pressed={open} onClick={toggle} title={open ? 'Ocultar la ayuda (F1 la muestra y la enfoca)' : 'Mostrar la ayuda junto al código (F1)'}>
      Ayuda
    </Button>
  );
  const panel = open ? (
    <aside
      className="hook-code__help"
      aria-label="Panel de ayuda"
      tabIndex={-1}
      ref={(el) => {
        pane.current = el;
      }}
    >
      <HookHelp topic={topic} />
    </aside>
  ) : null;
  return { open, button, onKeyDown, panel };
}

// ── Comprobar ───────────────────────────────────────────────────────────────────────────────────────────────────────────

export const AUTO_CHECK_MS = 1000;

export type CheckState =
  | { status: 'idle' }
  | { status: 'checking' }
  | { status: 'done'; text: string; ok: boolean; diagnostics: CodeCheckDiagnosticDto[]; exports?: string[] }
  | { status: 'timedOut'; text: string }
  | { status: 'failed'; text: string; error: string }
  /** El servidor no ofrece esta comprobación (400/404/405): «Comprobar» se esconde y se dice por qué. */
  | { status: 'unavailable'; reason: string };

/** Qué comprueba `useCodeCheck`: el `shared.cs` o una librería (`/code/check`), o el código de un step (`/code/check-step`). */
export type CodeCheckTarget = Omit<CodeCheckRequest, 'text'> | (Pick<StepCodeCheckRequest, 'language' | 'stepType' | 'stepId'> & { library?: undefined; function?: undefined });

const isStepTarget = (t: CodeCheckTarget): t is Extract<CodeCheckTarget, { stepId: string }> => 'stepId' in t;

/**
 * «Comprobar» el texto del editor sin guardarlo (`POST /packages/{id}/code/check`): `run()` ya, y automáticamente `AUTO_CHECK_MS` después del
 * último cambio. Una comprobación nueva corta la anterior. Sin paquete (`packageId` null) o sin texto no hace nada.
 */
export function useCodeCheck(packageId: string | null, request: CodeCheckTarget | null, text: string) {
  const api = useApi();
  const [state, setState] = useState<CheckState>({ status: 'idle' });
  const controller = useRef<AbortController | null>(null);
  const latest = useRef({ packageId, request, text });
  latest.current = { packageId, request, text };

  const run = useCallback(async () => {
    const { packageId: id, request: req, text: body } = latest.current;
    if (!id || !req) return;
    controller.current?.abort();
    const mine = new AbortController();
    controller.current = mine;
    setState({ status: 'checking' });
    try {
      const result = isStepTarget(req) ? await api.checkStepCode(id, { ...req, text: body }, mine.signal) : await api.checkCode(id, { ...req, text: body }, mine.signal);
      if (mine.signal.aborted) return;
      setState(
        result.timedOut
          ? { status: 'timedOut', text: body }
          : { status: 'done', text: body, ok: result.ok ?? !(result.diagnostics ?? []).some((d) => d.severity === 'error'), diagnostics: result.diagnostics ?? [], ...(result.exports ? { exports: result.exports } : {}) },
      );
    } catch (e) {
      if (mine.signal.aborted) return;
      if (isStepTarget(req) && e instanceof ApiError && [400, 404, 405].includes(e.status)) {
        setState({ status: 'unavailable', reason: 'Este servidor no comprueba el código de un step sin guardarlo: se verá al validar el workflow.' });
        return;
      }
      setState({ status: 'failed', text: body, error: errorMessage(e) });
    }
  }, [api]);

  const key = request ? `${request.language}|${request.library ?? ''}|${request.function ?? ''}|${isStepTarget(request) ? request.stepId : ''}` : null;
  const unavailable = state.status === 'unavailable';
  useEffect(() => {
    if (!packageId || key === null || text.trim() === '' || unavailable) return;
    const timer = window.setTimeout(() => void run(), AUTO_CHECK_MS);
    return () => window.clearTimeout(timer);
  }, [packageId, key, text, run, unavailable]);
  useEffect(() => () => controller.current?.abort(), []);

  const stale = (state.status === 'done' || state.status === 'timedOut' || state.status === 'failed') && state.text !== text;
  const markers: CodeDiagnostic[] =
    state.status === 'done' && !stale
      ? state.diagnostics.filter((d) => d.line != null && !d.file).map((d) => ({ line: d.line!, ...(d.column != null ? { column: d.column } : {}), severity: d.severity, message: d.message }))
      : [];
  return { state, run, stale, markers };
}

/** El resultado de «Comprobar» en el diálogo: «Sin errores» en verde o la lista de problemas (cada uno lleva a su línea). */
export function CodeCheckPanel({ check, onReveal, disabledReason }: { check: ReturnType<typeof useCodeCheck>; onReveal: (line: number, column?: number) => void; disabledReason?: string | null }) {
  const { state, stale } = check;
  if (state.status === 'unavailable') {
    return (
      <section className="hook-code__check" aria-label="Comprobación del código">
        <div className="hook-code__check-bar">
          <span role="status" className="hook-code__check-status" data-status="unavailable">
            {state.reason}
          </span>
        </div>
      </section>
    );
  }
  return (
    <section className="hook-code__check" aria-label="Comprobación del código">
      <div className="hook-code__check-bar">
        <Button size="sm" onClick={() => void check.run()} disabled={!!disabledReason || state.status === 'checking'} title={disabledReason ?? 'Compila el código del editor sin guardarlo (también se hace solo 1 s después de dejar de escribir)'}>
          Comprobar
        </Button>
        <span role="status" className="hook-code__check-status" data-status={state.status === 'done' ? (state.ok ? 'ok' : 'errors') : state.status}>
          {disabledReason
            ? disabledReason
            : state.status === 'checking'
              ? 'Comprobando…'
              : state.status === 'done'
                ? `${state.ok ? 'Sin errores' : plural(countOf(state.diagnostics, 'error'), 'error', 'errores')}${countOf(state.diagnostics, 'warning') ? ` · ${plural(countOf(state.diagnostics, 'warning'), 'aviso', 'avisos')}` : ''}${stale ? ' (el texto ha cambiado desde entonces)' : ''}`
                : state.status === 'timedOut'
                  ? 'El servidor no terminó la comprobación a tiempo: vuelve a intentarlo.'
                  : state.status === 'failed'
                    ? `No se pudo comprobar: ${state.error}`
                    : 'Sin comprobar todavía.'}
        </span>
      </div>
      {state.status === 'done' && state.diagnostics.length > 0 && (
        <ul className="hook-code__problems" aria-label="Problemas del código">
          {state.diagnostics.map((d, i) => (
            <li key={`${i}-${d.message}`} data-severity={d.severity}>
              {d.line != null && !d.file ? (
                <button type="button" className="hook-code__problem" onClick={() => onReveal(d.line!, d.column ?? undefined)}>
                  {`Línea ${d.line}${d.column != null ? `, columna ${d.column}` : ''}: ${d.message}`}
                </button>
              ) : (
                <span className="hook-code__problem">{`${d.file ? `${d.file}: ` : ''}${d.message}`}</span>
              )}
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}

const plural = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`;

function countOf(diagnostics: readonly CodeCheckDiagnosticDto[], severity: 'error' | 'warning'): number {
  return diagnostics.filter((d) => d.severity === severity).length;
}
