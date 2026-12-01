// Indicador de validación: errores locales al instante y, con «Validar», los del backend (errores y avisos). Cada error
// o aviso con step es un botón que lo selecciona en el lienzo.
import { useState } from 'react';
import { Button } from '../../shared/ui';
import { usePackages, useSecrets, useValidation, useWorkflow } from '../../state';
import { describeError, mergeValidationErrors } from './workflowNames';
import './workflows.css';

export function ValidationIndicator() {
  const { errors: local, actions } = useWorkflow();
  const { current } = usePackages();
  const { locked, openDialog } = useSecrets();
  // El resultado del backend vive en el estado compartido (lo lee también el inspector de un step C#) y caduca con cualquier edición.
  const { remote, warnings, failure, busy, validate: validateRemote } = useValidation();
  const [open, setOpen] = useState(false);

  const errors = mergeValidationErrors(local, remote ?? []);
  const validate = async () => {
    await validateRemote();
    setOpen(true);
  };

  // El servidor valida con claves bloqueadas devolviendo un error con `code: secrets_locked` y no un 423: se ofrece desbloquear.
  const needsUnlock = locked && (failure !== null || errors.some((e) => e.code === 'secrets_locked'));
  const warningText = warnings.length > 0 ? ` · ${warnings.length} ${warnings.length === 1 ? 'aviso' : 'avisos'}` : '';
  const summary =
    errors.length > 0
      ? `${errors.length} error${errors.length === 1 ? '' : 'es'} de validación${warningText}`
      : remote
        ? `Sin errores de validación${warningText}`
        : 'Sin errores locales';

  const select = (stepId: string | undefined) => actions.select(stepId ?? null);
  return (
    <div className="wf-validation">
      <Button size="sm" onClick={() => void validate()} busy={busy} disabled={!current} title={current ? undefined : 'Abre un paquete para validar en el servidor.'}>
        Validar
      </Button>
      <button
        type="button"
        className={`wf-validation__summary${errors.length > 0 ? ' wf-validation__summary--bad' : ''}`}
        aria-expanded={open}
        aria-controls="wf-validation-list"
        onClick={() => setOpen((o) => !o)}
      >
        {summary}
      </button>
      {open && (
        <div id="wf-validation-list" className="wf-validation__panel" role="region" aria-label="Errores de validación">
          {failure && <p role="alert">{failure}</p>}
          {needsUnlock && (
            <p>
              <Button size="sm" variant="primary" onClick={() => openDialog('Los steps LLM del workflow necesitan las claves cifradas.')}>
                Desbloquear claves…
              </Button>
            </p>
          )}
          {errors.length === 0 && warnings.length === 0 && !failure && <p className="muted">Nada que corregir.</p>}
          <ul>
            {errors.map((error, i) => (
              <li key={`e${i}`}>
                {error.stepId ? (
                  <button type="button" className="wf-link" onClick={() => select(error.stepId)}>
                    {describeError(error)}
                  </button>
                ) : (
                  describeError(error)
                )}
              </li>
            ))}
          </ul>
          {warnings.length > 0 && (
            <>
              <h3 className="wf-validation__heading">Avisos</h3>
              <ul aria-label="Avisos de validación">
                {warnings.map((warning, i) => (
                  <li key={`w${i}`}>
                    {warning.stepId ? (
                      <button type="button" className="wf-link" onClick={() => select(warning.stepId)}>
                        {warning.message}
                      </button>
                    ) : (
                      warning.message
                    )}
                  </li>
                ))}
              </ul>
            </>
          )}
        </div>
      )}
    </div>
  );
}
