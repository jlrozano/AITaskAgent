// Resumen de la ejecución: estado (región aria-live), duración, tokens y coste acumulados.
import { STATUS_LABEL, formatCost, formatDuration, formatTokens } from './runAggregates';
import type { RunController } from './useRunController';

export function RunSummary({ controller }: { controller: RunController }) {
  const { run, durationMs } = controller;
  const { status, totals, events } = run;
  return (
    <dl className="runs-summary">
      <div>
        <dt>Estado</dt>
        <dd>
          {/* aria-live sin role="status": el único status de la app es el de guardado de la cabecera. */}
          <span className={`runs-badge runs-badge--${status}`} data-testid="run-status" aria-live="polite" aria-atomic="true">
            {status}
          </span>
          <span className="visually-hidden"> ({STATUS_LABEL[status]})</span>
          {run.reconnecting && (
            <span className="runs-reconnecting" aria-live="polite">
              {' '}
              reconectando…
            </span>
          )}
        </dd>
      </div>
      {run.resumedFrom && (
        <div className="runs-summary__wide">
          <dt>Reanudada de</dt>
          <dd>
            <code>{run.resumedFrom}</code>
          </dd>
        </div>
      )}
      <div>
        <dt>Duración</dt>
        <dd>{formatDuration(durationMs)}</dd>
      </div>
      <div>
        <dt>Eventos</dt>
        <dd>{events.length}</dd>
      </div>
      <div>
        <dt>Tokens</dt>
        <dd title={`Prompt ${formatTokens(totals.promptTokens)} · respuesta ${formatTokens(totals.completionTokens)}`}>{formatTokens(totals.tokens)}</dd>
      </div>
      <div>
        <dt>Coste</dt>
        <dd>{formatCost(totals.costUsd)}</dd>
      </div>
    </dl>
  );
}
