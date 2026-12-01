import type { ComponentType } from 'react';
import type { JsonSchema, JsonValue } from '../../api/types';

/**
 * Formulario de los parámetros de una plantilla. Lo pone la app (es `ParametersForm` de la feature `inspector`): las features no
 * se importan entre sí.
 */
export type ParametersFormComponent = ComponentType<{
  parameters: JsonSchema | undefined;
  values: Record<string, JsonValue>;
  onChange: (name: string, value: JsonValue | undefined) => void;
}>;
