import type { LoadReportDto } from '../../api/types';
import { Button } from '../../shared/ui';
import { describeProblemCode, describeSkipReason, ORIGIN_TEXT } from './pluginModel';

export interface PluginLoadResultProps {
  report: LoadReportDto;
  restartRequired: boolean;
  onClose: () => void;
}

/** Qué hizo la instalación: los steps registrados, los que se dejaron fuera y por qué, problemas y notas del cargador. */
export function PluginLoadResult({ report, restartRequired, onClose }: PluginLoadResultProps) {
  return (
    <section className="pl-result" aria-label={`Resultado de instalar ${report.id}`}>
      <header className="pl-result__head">
        <h4>
          {report.id} {report.version} instalado <span className="pl-badge pl-badge--origin">{ORIGIN_TEXT[report.origin]}</span>
        </h4>
        <Button size="sm" variant="ghost" onClick={onClose}>
          Cerrar
        </Button>
      </header>
      {restartRequired && (
        <p className="pl-warning" role="status">
          Esta versión se carga al reiniciar el backend: hasta entonces siguen los steps de la versión que ya estaba cargada.
        </p>
      )}
      <h5>Steps registrados ({report.registered.length})</h5>
      {report.registered.length === 0 ? (
        <p className="muted">Ninguno nuevo en esta instalación.</p>
      ) : (
        <ul className="pl-result__list">
          {report.registered.map((s) => (
            <li key={s.tag}>
              <code>{s.tag}</code> <span className="muted">{s.type}</span>
            </li>
          ))}
        </ul>
      )}
      {report.skipped.length > 0 && (
        <>
          <h5>Steps que se dejaron fuera ({report.skipped.length})</h5>
          <ul className="pl-result__list">
            {report.skipped.map((s) => (
              <li key={`${s.type}:${s.reason}`} data-reason={s.reason}>
                <code>{s.type}</code>: {describeSkipReason(s.reason)}
                {s.message && <span className="muted"> ({s.message})</span>}
              </li>
            ))}
          </ul>
        </>
      )}
      {report.problems.length > 0 && (
        <ul className="pl-result__problems" aria-label="Problemas de la instalación">
          {report.problems.map((p, i) => (
            <li key={`${p.code}:${i}`} data-code={p.code}>
              <strong>{describeProblemCode(p.code)}</strong> <code>{p.code}</code>
              {p.message && <span> — {p.message}</span>}
            </li>
          ))}
        </ul>
      )}
      {report.notes.length > 0 && (
        <ul className="muted pl-result__notes" aria-label="Notas del cargador">
          {report.notes.map((n, i) => (
            <li key={i}>{n}</li>
          ))}
        </ul>
      )}
    </section>
  );
}
