import type { FieldInputProps } from './types';

/**
 * Selector múltiple de nombres de un ScriptStep (§18): `uses` ofrece las librerías del paquete abierto y `allow` las funciones del host que existen en
 * el servidor. Un nombre que el documento ya tenía y que no se ofrece se muestra marcado como «no disponible» y se conserva hasta que se desmarque. Sin
 * ninguno, quita la propiedad. En `allow`, una función que este host no concedería lleva el aviso: el step fallará al ejecutarse.
 */
export function ScriptNamesField({ descriptor, value, onChange, control, context }: FieldInputProps) {
  const isHost = descriptor.name === 'allow';
  const options: { name: string; description?: string | null; grantable: boolean }[] = isHost
    ? (context.scriptHostFunctions ?? [])
    : (context.scriptLibraries ?? []).map((name) => ({ name, grantable: true }));
  const selected = Array.isArray(value) ? value.filter((v): v is string => typeof v === 'string') : [];
  const available = new Set(options.map((o) => o.name));
  const missing = selected.filter((name) => !available.has(name));
  const emit = (names: string[]) => onChange(names.length === 0 ? undefined : names);
  const toggle = (name: string, on: boolean) => emit(on ? [...selected, name] : selected.filter((n) => n !== name));
  let first = true;
  const idFor = () => {
    if (!first) return undefined;
    first = false;
    return control.id;
  };

  return (
    <div className="inspector-tools" role="group" aria-label={descriptor.name} aria-describedby={control['aria-describedby']}>
      {options.length === 0 && missing.length === 0 && (
        <p className="muted">{isHost ? 'Este servidor no ofrece funciones del host.' : 'El paquete no tiene librerías JS. Añádelas en Configuración del workflow → Librerías JS.'}</p>
      )}
      {options.map((option) => (
        <label key={option.name} className="inspector-tools__item">
          <input
            id={idFor()}
            type="checkbox"
            aria-label={option.name}
            checked={selected.includes(option.name)}
            onChange={(e) => toggle(option.name, e.target.checked)}
          />
          <span className="inspector-tools__name">{option.name}</span>
          {option.description && <span className="inspector-tools__desc">{option.description}</span>}
          {isHost && !option.grantable && selected.includes(option.name) && (
            <span className="inspector-tools__desc" role="note">
              {' '}
              Este host no la concede: el step fallará al ejecutarse.
            </span>
          )}
        </label>
      ))}
      {missing.length > 0 && (
        <fieldset className="inspector-tools__group inspector-tools__group--missing">
          <legend>No disponibles</legend>
          {missing.map((name) => (
            <label key={name} className="inspector-tools__item">
              <input id={idFor()} type="checkbox" aria-label={`${name} (no disponible)`} checked onChange={() => toggle(name, false)} />
              <span className="inspector-tools__name">{name}</span>
              <span className="inspector-tools__desc">
                {isHost ? 'Este servidor no la ofrece' : 'El paquete no tiene esa librería'}; se conserva en el documento hasta que la quites.
              </span>
            </label>
          ))}
        </fieldset>
      )}
    </div>
  );
}
