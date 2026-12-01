// Schema de entrada del workflow: el `inputSchema` del primer step de la raíz, cargado desde el workspace.
import { useEffect, useState } from 'react';
import type { JsonSchema, JsonValue } from '../../api/types';
import { useEnvironment, useWorkflow } from '../../state';

export interface InputSchemaInfo {
  /** Id del primer step y nombre del schema que declara. */
  stepId: string;
  name: string;
  schema: JsonSchema;
}

const isSchema = (value: JsonValue): boolean => typeof value === 'object' && value !== null && !Array.isArray(value);

/** `null` mientras no hay schema declarado, no se ha cargado o no se pudo leer (entonces no se valida nada). */
export function useInputSchema(): InputSchemaInfo | null {
  const { document } = useWorkflow();
  const { loadSchema } = useEnvironment();
  const first = document?.steps[0];
  const stepId = first?.id;
  const name = first?.inputSchema;
  const [loaded, setLoaded] = useState<InputSchemaInfo | null>(null);

  useEffect(() => {
    if (!stepId || !name) return;
    let alive = true;
    loadSchema(name).then(
      (schema) => alive && setLoaded(isSchema(schema) ? { stepId, name, schema: schema as JsonSchema } : null),
      () => alive && setLoaded(null),
    );
    return () => {
      alive = false;
    };
  }, [loadSchema, stepId, name]);

  return loaded && loaded.stepId === stepId && loaded.name === name ? loaded : null;
}
