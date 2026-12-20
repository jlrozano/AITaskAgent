import type { JsonValue, ToolDto } from '../../../api/types';
import type { CodeCompletionSource, CodeDiagnostic } from '../../../shared/code';
import type { FieldControlProps } from '../../../shared/ui';
import type { FieldDescriptor } from '../schemaToFields';

/** El paquete abierto no es de confianza: el servidor no da sus tools (las de las extensiones) hasta que se confíe en él. */
export interface ToolsTrust {
  message: string | null;
  /** Abre el diálogo de confianza del paquete. */
  onTrust?: () => void;
}

/** Listas del entorno que alimentan los desplegables de algunos campos. */
export interface FieldContext {
  profiles: string[];
  prompts: string[];
  /** Tools que ofrece el entorno actual (GET /api/tools). */
  tools: ToolDto[];
  /** Presente cuando la lista de tools está vacía por falta de confianza (no es «no hay tools»). */
  toolsTrust?: ToolsTrust;
  /** Librerías JS del paquete abierto (`uses` de un ScriptStep, §18). */
  scriptLibraries?: string[];
  /** Funciones del host que existen en el servidor (`allow` de un ScriptStep, §18) y si este host las concedería. */
  scriptHostFunctions?: { name: string; description?: string | null; grantable: boolean }[];
  /** Editor de código de UN step: problemas de su código (línea dentro del código) y autocompletado que necesita el estado de la aplicación. */
  code?: {
    diagnostics?: CodeDiagnostic[];
    /** C# con Roslyn sobre la unidad del paquete abierto (cuerpo de este CSharpStep). */
    csharp?: CodeCompletionSource;
    /** El step cuyo código se edita (solo con UN step seleccionado de tipo ScriptStep o CSharpStep): activa el diálogo de código de los hooks. */
    step?: { id: string; type: 'ScriptStep' | 'CSharpStep' };
    /** Plantillas `{{ input… / context… }}` de los prompts. */
    templates?: CodeCompletionSource;
  };
}

/** Props comunes de los campos. `value` undefined = propiedad ausente (rige el valor por defecto del step). */
export interface FieldInputProps {
  descriptor: FieldDescriptor;
  value: JsonValue | undefined;
  /** `undefined` quita la propiedad del documento. */
  onChange: (value: JsonValue | undefined) => void;
  /** id, aria-describedby, aria-invalid y aria-required que da `Field`. */
  control: FieldControlProps;
  context: FieldContext;
}
