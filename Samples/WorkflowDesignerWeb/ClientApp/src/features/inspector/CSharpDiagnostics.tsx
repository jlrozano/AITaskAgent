// Diagnósticos del compilador de un step C# (§15.4): cada error trae `codeLine` (la línea dentro del código del step) y `column`; aquí se
// muestran con el texto de esa línea y un botón que la selecciona en el editor del código (que es un diálogo de la rejilla: si no está abierto,
// el botón lo abre con el «…» de `code`). El YAML se queda con la línea del mensaje.
import type { ValidationErrorDto } from '../../api/types';
import { findCodeEditor, revealLine } from '../../shared/code';

/** Los errores del compilador de este step: los que traen la línea dentro del código. */
export function codeErrorsOf(errors: readonly ValidationErrorDto[], stepId: string): ValidationErrorDto[] {
  return errors.filter((e) => e.stepId === stepId && e.codeLine !== undefined);
}

/** Selecciona la línea `line` (desde 1) del editor del código del step que haya en pantalla (C# o JavaScript) y le da el foco. */
function selectCodeLine(line: number, column: number | undefined, language: 'csharp' | 'javascript', field: string): void {
  const reveal = () => revealLine(findCodeEditor(language), line, { column, selectToEnd: true });
  if (reveal()) return;
  // El diálogo se acaba de abrir: su foco inicial llega después, así que la selección se hace cuando ya ha pasado.
  document.querySelector<HTMLButtonElement>(`button[aria-label="Editar ${field}"]`)?.click();
  setTimeout(reveal, 0);
}

export function CSharpDiagnostics({
  errors,
  code,
  language = 'csharp',
  field = 'code',
}: {
  errors: readonly ValidationErrorDto[];
  code: string;
  /** Lenguaje del editor del código (un ScriptStep trae sus errores de sintaxis con la misma forma). */
  language?: 'csharp' | 'javascript';
  /** Propiedad que guarda el código (`code` en C#, `script` en un ScriptStep). */
  field?: string;
}) {
  if (errors.length === 0) return null;
  const lines = code.replace(/\r\n/g, '\n').split('\n');
  return (
    <ul className="inspector-errors csharp-diagnostics" aria-label="Errores del compilador">
      {errors.map((e, i) => (
        <li key={`${i}-${e.message}`} role="alert">
          <button type="button" className="inspector-link" onClick={() => selectCodeLine(e.codeLine!, e.column, language, field)}>
            Línea {e.codeLine}
            {e.column !== undefined ? `, columna ${e.column}` : ''}
          </button>
          : {e.message.replace(/^Step '[^']*': /, '')}
          {lines[e.codeLine! - 1] !== undefined && (
            <pre className="csharp-diagnostics__line">
              <code>{lines[e.codeLine! - 1]}</code>
            </pre>
          )}
        </li>
      ))}
    </ul>
  );
}
