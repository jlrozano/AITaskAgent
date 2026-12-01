// Lo que se pinta sobre un nodo además de su identidad: estado de la última ejecución y avisos de validación.
import type { StepRunInfo } from '../../../state';

const RUN_LABEL: Record<StepRunInfo['state'], string> = {
  idle: 'sin ejecutar',
  running: 'en curso',
  suspended: 'suspendido',
  ok: 'correcto',
  failed: 'fallido',
};

export function formatDuration(ms: number): string {
  return ms < 1000 ? `${Math.round(ms)} ms` : `${(ms / 1000).toFixed(1)} s`;
}

export function formatCost(usd: number): string {
  return `$${usd < 0.01 ? usd.toFixed(4) : usd.toFixed(2)}`;
}

/** Línea de estado de ejecución; nada si el step no ha corrido. */
export function RunBadge({ run }: { run: StepRunInfo | undefined }) {
  if (!run || run.state === 'idle') return null;
  const figures = [
    run.durationMs !== undefined ? formatDuration(run.durationMs) : null,
    run.tokens ? `${run.tokens} tok` : null,
    run.costUsd ? formatCost(run.costUsd) : null,
  ].filter(Boolean);
  return (
    <div className={`canvas-run canvas-run--${run.state}`} title={run.error}>
      <span className="canvas-run__dot" aria-hidden="true" />
      <span>{RUN_LABEL[run.state]}</span>
      {figures.length > 0 && <span className="canvas-run__figures">{figures.join(' · ')}</span>}
      {run.error && <span className="visually-hidden">: {run.error}</span>}
    </div>
  );
}

/** Texto de estado de ejecución de una línea (para el tooltip); vacío si el step no ha corrido. */
export function runSummary(run: StepRunInfo | undefined): string {
  if (!run || run.state === 'idle') return '';
  const figures = [
    run.durationMs !== undefined ? formatDuration(run.durationMs) : null,
    run.tokens ? `${run.tokens} tok` : null,
    run.costUsd ? formatCost(run.costUsd) : null,
  ].filter(Boolean);
  return [RUN_LABEL[run.state], ...figures, run.error].filter(Boolean).join(' · ');
}

/** Estado de ejecución compacto para las cajas pequeñas: un punto de color; el detalle, en el tooltip de la caja y para lectores de pantalla. */
export function RunDot({ run }: { run: StepRunInfo | undefined }) {
  if (!run || run.state === 'idle') return null;
  return (
    <span className={`canvas-run canvas-run--${run.state}`} data-testid="run-dot">
      <span className="canvas-run__dot" aria-hidden="true" />
      <span className="visually-hidden">{runSummary(run)}</span>
    </span>
  );
}

/** Tooltip de una caja: nombre completo, tag, descripción si la hay y estado de ejecución. */
export function nodeTooltip(step: { id: string; properties: Record<string, unknown> }, tag: string, run: StepRunInfo | undefined): string {
  const description = typeof step.properties.description === 'string' ? step.properties.description : '';
  return [step.id, tag, description, runSummary(run)].filter(Boolean).join('\n');
}

/** Marca de aviso con los mensajes de validación del step (en `title` y para lectores de pantalla). */
export function IssueMark({ issues }: { issues: string[] }) {
  if (issues.length === 0) return null;
  const text = issues.join('\n');
  return (
    <span className="canvas-issue" title={text} role="img" aria-label={`Errores: ${issues.join('; ')}`}>
      !
    </span>
  );
}

export function nodeClassName(base: string, data: { category: string; run: StepRunInfo | undefined; issues: string[]; dropTarget: boolean }, selected: boolean): string {
  return [
    base,
    `canvas-cat--${data.category}`,
    `canvas-state--${data.run?.state ?? 'idle'}`,
    selected && 'is-selected',
    data.issues.length > 0 && 'has-issues',
    data.dropTarget && 'is-drop-target',
  ]
    .filter(Boolean)
    .join(' ');
}
