// Editor de la entrada JSON de la ejecución, con validación de parseo, ejemplos y botones Ejecutar/Cancelar.
import { CodeEditor, type SchemaNode } from '../../shared/code';
import { Button, Field } from '../../shared/ui';
import type { RunController } from './useRunController';
import { SchemaHint } from './SchemaHint';

export function RunInputEditor({ controller }: { controller: RunController }) {
  const { input, changeInput, parsed, execute, active, run, blocked, validationErrors, selectStep } = controller;
  const { examples } = controller.runInput;
  const parseError = parsed.ok ? null : parsed.message;

  return (
    <div className="runs-input">
      <Field label="Entrada de la ejecución (JSON)" error={parseError}>
        {(control) => (
          <CodeEditor
            {...control}
            className="runs-input__text"
            language="json"
            rows={3}
            value={input}
            jsonSchema={(controller.runInput.schema as SchemaNode | null) ?? null}
            onChange={changeInput}
          />
        )}
      </Field>
      <SchemaHint controller={controller} />
      <div className="runs-input__actions">
        <Button variant="primary" size="sm" onClick={() => void execute()} disabled={active} busy={run.status === 'starting'}>
          Ejecutar
        </Button>
        <Button size="sm" onClick={() => void run.cancel()} disabled={!active}>
          Cancelar
        </Button>
        <Button size="sm" variant="ghost" onClick={run.reset} disabled={active || run.status === 'idle'}>
          Limpiar
        </Button>
        <label className="runs-input__examples">
          <span className="visually-hidden">Ejemplos de entrada</span>
          <select
            aria-label="Ejemplos de entrada"
            value=""
            onChange={(e) => {
              const example = examples.find((x) => x.label === e.target.value);
              if (example) changeInput(example.text);
            }}
          >
            <option value="">Ejemplos…</option>
            {examples.map((example) => (
              <option key={example.label} value={example.label}>
                {example.label}
              </option>
            ))}
          </select>
        </label>
      </div>
      {blocked && (
        <div role="alert" className="runs-blocked">
          <p>
            No se ejecuta: el documento tiene {validationErrors.length} error{validationErrors.length === 1 ? '' : 'es'} de
            validación. Corrígelos y vuelve a intentarlo.
          </p>
          <ul>
            {validationErrors.slice(0, 5).map((error, index) => (
              <li key={index}>
                {error.stepId ? (
                  <button type="button" className="runs-link" onClick={() => selectStep(error.stepId ?? null)}>
                    {error.message}
                  </button>
                ) : (
                  error.message
                )}
              </li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}
