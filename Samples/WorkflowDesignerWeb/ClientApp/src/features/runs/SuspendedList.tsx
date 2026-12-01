// «Ejecuciones suspendidas»: las que conoce el servidor (también las que sobreviven a un reinicio). Cada una se
// reanuda con una respuesta o se descarta de la lista.
import { useState } from 'react';
import { Button } from '../../shared/ui';
import { useRun } from '../../state';
import { ResponseEditor } from './ResponseEditor';
import { formatSuspendedAt } from './suspension';
import { useResumeAction } from './useResumeAction';

export function SuspendedList() {
  const { suspended, suspendedError, discardSuspended, runId, status } = useRun();
  const [open, setOpen] = useState<string | null>(null);
  const action = useResumeAction();
  // La ejecución que se está viendo (suspendida) ya tiene su propio bloque de respuesta.
  const items = suspended.filter((s) => !(status === 'suspended' && s.runId === runId));
  if (items.length === 0 && !suspendedError) return null;

  return (
    <section className="runs-suspended" aria-label="Ejecuciones suspendidas">
      <h3 className="runs-suspended__title">Ejecuciones suspendidas</h3>
      {suspendedError && <p className="muted">No se pudo leer la lista: {suspendedError}</p>}
      <ul className="runs-suspended__list">
        {items.map((item) => {
          const name = item.workflow ?? '(sin nombre)';
          return (
            <li key={item.runId} className="runs-suspended__item">
              <div className="runs-suspended__head">
                <strong>{name}</strong>
                <span className="muted">
                  {' '}
                  · step <code>{item.stepId}</code> · {formatSuspendedAt(item.suspendedAt)}
                </span>
              </div>
              {item.resumable === false && (
                <p className="runs-suspended__lost">
                  <span className="runs-badge runs-badge--failed">No reanudable</span> El contexto estaba en memoria y se perdió al
                  reiniciar; configura Storage.Context como file para poder reanudar tras un reinicio. Solo se puede descartar.
                </p>
              )}
              <p className="runs-suspended__msg">{item.message}</p>
              <div className="runs-suspended__actions">
                <Button
                  size="sm"
                  disabled={item.resumable === false}
                  aria-expanded={open === item.runId}
                  aria-label={`Responder a ${name} (${item.runId})`}
                  onClick={() => {
                    action.clearError();
                    setOpen(open === item.runId ? null : item.runId);
                  }}
                >
                  Reanudar con respuesta
                </Button>
                <Button
                  size="sm"
                  variant="ghost"
                  aria-label={`Descartar ${name} (${item.runId})`}
                  onClick={() => discardSuspended(item.runId)}
                >
                  Descartar
                </Button>
              </div>
              {open === item.runId && (
                <ResponseEditor
                  label={`Respuesta para ${item.runId}`}
                  runId={item.runId}
                  action={action}
                  rows={2}
                  onResumed={() => setOpen(null)}
                />
              )}
            </li>
          );
        })}
      </ul>
    </section>
  );
}
