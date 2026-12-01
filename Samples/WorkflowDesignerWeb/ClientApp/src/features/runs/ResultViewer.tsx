// Visor del resultado final o del error de la ejecución, con copia al portapapeles.
import { copyText } from '../../shared/clipboard';
import { Button, useToast } from '../../shared/ui';
import type { RunController } from './useRunController';

export function ResultViewer({ controller }: { controller: RunController }) {
  const { run, result, errorText, errorType } = controller;
  const { show } = useToast();

  const text = errorText ?? (result && result.result !== undefined ? JSON.stringify(result.result, null, 2) : null);
  if (text === null) {
    return <p className="muted">{run.status === 'idle' ? 'Aún no hay resultado.' : 'La ejecución no ha terminado o no devolvió resultado.'}</p>;
  }
  const isError = errorText !== null;
  const copy = async () => show((await copyText(text)) ? 'Copiado al portapapeles.' : 'No se pudo copiar.', 'info');

  return (
    <div className="runs-result">
      <div className="runs-result__bar">
        <strong>{isError ? 'Error' : 'Resultado'}</strong>
        {isError && errorType && (
          <span className="runs-badge runs-badge--failed" aria-label={`Tipo de error: ${errorType}`}>
            {errorType}
          </span>
        )}
        <Button size="sm" onClick={() => void copy()}>
          {isError ? 'Copiar error' : 'Copiar resultado'}
        </Button>
      </div>
      <pre className={isError ? 'runs-result__body runs-result__body--error' : 'runs-result__body'} aria-label={isError ? 'Error de la ejecución' : 'Resultado de la ejecución'}>
        {text}
      </pre>
    </div>
  );
}
