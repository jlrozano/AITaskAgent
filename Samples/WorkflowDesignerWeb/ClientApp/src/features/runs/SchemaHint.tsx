// Ayuda sobre la entrada: claves que espera el schema del primer step y, si la entrada no lo cumple, el aviso.
import { Button } from '../../shared/ui';
import type { RunController } from './useRunController';

export function SchemaHint({ controller }: { controller: Pick<RunController, 'runInput'> }) {
  const { expected, schemaIssues, useSchemaExample, hasSchemaExample } = controller.runInput;
  if (!expected) return null;
  return (
    <div className="runs-schema">
      <p className="runs-schema__expected">
        Entrada esperada por <strong>{expected.stepId}</strong>: {expected.keys.length > 0 ? expected.keys.join('; ') : `schema «${expected.schemaName}»`}
      </p>
      {schemaIssues.length > 0 && (
        <div className="runs-schema__warn" role="group" aria-label="La entrada no cumple el schema">
          <p>
            La entrada no cumple el schema «{expected.schemaName}»; no se ejecuta hasta corregirla.
          </p>
          <ul>
            {schemaIssues.slice(0, 5).map((issue) => (
              <li key={issue}>{issue}</li>
            ))}
          </ul>
          {hasSchemaExample && (
            <Button size="sm" onClick={useSchemaExample}>
              Usar el ejemplo del schema
            </Button>
          )}
        </div>
      )}
    </div>
  );
}
