// Avisos de la pestaña «Hooks»: lista de hooks del servidor vacía o ilegible, y reintentos caros con validadores.
import type { StepNodeDto } from '../../api/types';
import { useHooks } from '../../state';

/** Texto del aviso de reintentos (el servidor emite uno equivalente al validar). */
export const RETRY_WARNING =
  'Un validador en un step ExecStep o ScriptStep repite el step entero en cada intento: ExecStep vuelve a lanzar el proceso y ScriptStep ejecuta el código otra vez. Se recomienda maxRetries: 1.';

/** True si el step repite trabajo caro al fallar un validador: ExecStep/ScriptStep con `maxRetries` explícito mayor que 1. */
export function retriesWarning(step: StepNodeDto): boolean {
  if (step.type !== 'ExecStep' && step.type !== 'ScriptStep') return false;
  if (!step.validators?.length && !step.resultValidators?.length) return false;
  const retries = step.properties.maxRetries;
  return typeof retries === 'number' && retries > 1;
}

export function HooksNotes({ steps }: { steps: StepNodeDto[] }) {
  const { hooks: registered, error } = useHooks();
  return (
    <>
      {registered.length === 0 && (
        <p className="inspector-note" role="note">
          {error ? `No se pudo leer la lista de hooks: ${error}` : 'El servidor no tiene hooks ni validadores registrados: los registra el host, una extensión o una unidad C#.'}
        </p>
      )}
      {steps.some(retriesWarning) && (
        <p className="inspector-warning" role="note" aria-label="Aviso de reintentos">
          {RETRY_WARNING}
        </p>
      )}
    </>
  );
}
