// Tabla por step de la ejecución. Pulsar una fila selecciona el step en el lienzo.
import { formatCost, formatDuration, formatTokens, type StepRow } from './runAggregates';

const STATE_LABEL: Record<StepRow['state'], string> = {
  idle: 'pendiente',
  running: 'en curso',
  suspended: 'suspendido',
  ok: 'ok',
  failed: 'fallido',
};

export interface StepTableProps {
  rows: readonly StepRow[];
  selection: string | null;
  onSelect: (stepId: string) => void;
  /**
   * Ids de los steps del workflow. Una fila cuyo id no esté aquí es de un step que otro creó al ejecutarse (`nextStep` de un ScriptStep, `NextSteps` de un
   * CSharpStep): no está en el lienzo, así que se enseña sangrada y marcada como dinámica (§18.5). Sin esta lista todas las filas se tratan como del workflow.
   */
  knownIds?: ReadonlySet<string>;
}

export function StepTable({ rows, selection, onSelect, knownIds }: StepTableProps) {
  if (rows.length === 0) return <p className="muted">Sin steps todavía: ejecuta el workflow.</p>;
  return (
    <table className="runs-table">
      <caption className="visually-hidden">Steps de la ejecución</caption>
      <thead>
        <tr>
          <th scope="col">Step</th>
          <th scope="col">Estado</th>
          <th scope="col">Duración</th>
          <th scope="col">Intentos</th>
          <th scope="col">Tokens</th>
          <th scope="col">Coste</th>
        </tr>
      </thead>
      <tbody>
        {rows.map((row) => (
          <tr
            key={row.stepId}
            data-dynamic={knownIds && !knownIds.has(row.stepId) ? 'true' : undefined}
            className={[
              'runs-table__row',
              row.stepId === selection ? 'runs-table__row--selected' : '',
              knownIds && !knownIds.has(row.stepId) ? 'runs-table__row--dynamic' : '',
            ]
              .filter(Boolean)
              .join(' ')}
          >
            <th scope="row">
              <button type="button" className="runs-link" aria-label={`Seleccionar ${row.stepId}`} onClick={() => onSelect(row.stepId)}>
                {row.stepId}
              </button>
              {knownIds && !knownIds.has(row.stepId) && (
                <span className="runs-table__dynamic" title="Lo creó otro step al ejecutarse: no está en el workflow ni en el lienzo.">
                  {' '}
                  dinámico
                </span>
              )}
            </th>
            <td>
              <span className={`runs-badge runs-badge--${row.state}`}>{STATE_LABEL[row.state]}</span>
              {row.errorType && (
                <span className="runs-badge runs-badge--failed runs-table__type" title="Tipo de error">
                  {row.errorType}
                </span>
              )}
              {row.error && <span className="runs-table__error"> {row.error}</span>}
            </td>
            <td>{formatDuration(row.durationMs)}</td>
            <td>{row.attempts}</td>
            <td>{formatTokens(row.tokens)}</td>
            <td>{formatCost(row.costUsd)}</td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}
