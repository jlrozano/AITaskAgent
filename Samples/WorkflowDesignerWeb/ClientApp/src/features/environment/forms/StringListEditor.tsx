import { Button } from '../../../shared/ui';

export interface StringListEditorProps {
  /** Nombre del grupo («Argumentos», «Carpetas adicionales»): da nombre accesible a filas y botones. */
  label: string;
  hint?: string;
  items: string[];
  onChange: (items: string[]) => void;
  placeholder?: string;
}

/** Lista de textos: una fila por elemento, con alta y baja. */
export function StringListEditor({ label, hint, items, onChange, placeholder }: StringListEditorProps) {
  return (
    <fieldset className="env-strings">
      <legend>{label}</legend>
      {hint && <p className="ui-field__hint">{hint}</p>}
      {items.map((item, i) => (
        <div className="env-fallbacks__row" key={i}>
          <input
            aria-label={`${label} ${i + 1}`}
            placeholder={placeholder}
            value={item}
            onChange={(e) => onChange(items.map((x, j) => (j === i ? e.target.value : x)))}
          />
          <Button size="sm" variant="ghost" aria-label={`Quitar ${label} ${i + 1}`} onClick={() => onChange(items.filter((_, j) => j !== i))}>
            Quitar
          </Button>
        </div>
      ))}
      <Button size="sm" onClick={() => onChange([...items, ''])}>
        Añadir a «{label}»
      </Button>
    </fieldset>
  );
}
