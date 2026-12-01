import { CodeEditor } from '../../../shared/code';
import type { FieldInputProps } from './types';

/**
 * Prompt: nombre de una plantilla del workspace o texto en línea. El desplegable elige una plantilla existente (escribe su nombre); el
 * texto en línea se edita en el editor de código como texto libre, con las expresiones `{{ … }}` resaltadas y autocompletadas.
 */
export function PromptField(props: FieldInputProps) {
  const { descriptor, value, onChange, context, control } = props;
  const isTemplate = typeof value === 'string' && context.prompts.includes(value);
  const text = typeof value === 'string' ? value : value === undefined || value === null ? '' : String(value);
  return (
    <div className="inspector-prompt">
      <select
        aria-label={`Plantilla de ${descriptor.name}`}
        value={isTemplate ? value : ''}
        onChange={(e) => onChange(e.target.value === '' ? undefined : e.target.value)}
      >
        <option value="">(texto en línea)</option>
        {context.prompts.map((p) => (
          <option key={p} value={p}>
            {p}
          </option>
        ))}
      </select>
      <CodeEditor
        {...control}
        language="text"
        rows={4}
        value={text}
        completions={context.code?.templates ? [context.code.templates] : undefined}
        onChange={(next) => onChange(next === '' && !descriptor.required ? undefined : next)}
      />
      {isTemplate && <p className="ui-field__hint">Usa la plantilla «{value}» del workspace.</p>}
    </div>
  );
}
