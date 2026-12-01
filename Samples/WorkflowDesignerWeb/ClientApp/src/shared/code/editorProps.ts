import type { SchemaNode } from './completion/jsonSchema';
import type { CodeCompletionSource, CodeDiagnostic, CodeLanguage } from './types';

/** Props del editor de código. Los atributos aria y `id` llegan tal cual de `Field` (la etiqueta queda unida al editor). */
export interface CodeEditorProps {
  value: string;
  onChange?: (next: string) => void;
  language: CodeLanguage;
  readOnly?: boolean;
  /** Como `readOnly`, y además apagado (no editable por falta de permisos o de paquete). */
  disabled?: boolean;
  /** Alto mínimo en líneas (el editor crece hasta un máximo y luego desplaza). */
  rows?: number;
  /** Fuentes de autocompletado propias (se suman a las del lenguaje: palabras clave, snippets, variables locales de JS). */
  completions?: readonly CodeCompletionSource[];
  /** Problemas que vienen de fuera (compilador, validación del servidor), por línea y columna (desde 1). */
  diagnostics?: readonly CodeDiagnostic[];
  /** Solo JSON: schema para proponer claves y valores y avisar de lo que no cumple. */
  jsonSchema?: SchemaNode | null;
  /** Texto de ayuda con el editor vacío. */
  placeholder?: string;
  className?: string;
  id?: string;
  'aria-label'?: string;
  'aria-labelledby'?: string;
  'aria-describedby'?: string;
  'aria-invalid'?: boolean | 'true' | 'false';
  'aria-required'?: boolean | 'true' | 'false';
  onBlur?: () => void;
}
