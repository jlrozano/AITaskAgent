import { useId, useMemo, useRef, useState, type KeyboardEvent } from 'react';
import { filterOptions, type ComboboxOption } from './comboboxFilter';

export interface ComboboxProps {
  /** `id` del input (el que da `Field`); lo une a su etiqueta. */
  id?: string;
  options: readonly ComboboxOption[];
  value: string;
  /** Se llama al elegir una opción de la lista; lo escrito en el filtro no es un valor salvo con `allowCustom`. */
  onChange: (value: string) => void;
  /** Admite un valor que no está en la lista: al escribir aparece «Usar «texto»» como última opción (elegir o escribir). */
  allowCustom?: boolean;
  placeholder?: string;
  disabled?: boolean;
  /** Tope de opciones que se dibujan a la vez; el resto se alcanza filtrando. */
  maxVisible?: number;
  'aria-describedby'?: string;
  'aria-invalid'?: true;
  'aria-required'?: true;
  'aria-label'?: string;
}

/**
 * Elección entre una lista larga (cientos de modelos): se filtra escribiendo y se maneja con teclado (↓ ↑ Inicio Fin mueven,
 * Intro elige, Esc cierra, Tab sale). Solo permite elegir de la lista; el valor actual se ve aunque no esté en ella.
 * Patrón WAI-ARIA «combobox con listbox» (foco en el input, `aria-activedescendant` en la opción activa).
 */
export function Combobox({ id, options, value, onChange, allowCustom = false, placeholder, disabled, maxVisible = 100, ...aria }: ComboboxProps) {
  const generated = useId();
  const inputId = id ?? `${generated}-input`;
  const listId = `${generated}-list`;
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState('');
  const [active, setActive] = useState(0);
  const inputRef = useRef<HTMLInputElement>(null);

  const { items: matches, total } = useMemo(() => filterOptions(options, open ? query : '', maxVisible), [options, open, query, maxVisible]);
  const typed = query.trim();
  const offerCustom = allowCustom && open && typed !== '' && !options.some((o) => o.value.toLowerCase() === typed.toLowerCase());
  const items = useMemo(() => (offerCustom ? [...matches, { value: typed, label: `Usar «${typed}»` }] : matches), [matches, offerCustom, typed]);
  const optionId = (index: number) => `${generated}-opt-${index}`;
  const activeIndex = Math.min(active, Math.max(0, items.length - 1));

  const close = () => {
    setOpen(false);
    setQuery('');
  };
  const choose = (option: ComboboxOption | undefined) => {
    if (option) onChange(option.value);
    close();
  };
  const show = () => {
    if (!open) {
      setOpen(true);
      // La opción actual queda activa para que Intro no cambie nada si no se mueve.
      const at = options.findIndex((o) => o.value === value);
      setActive(at >= 0 && at < maxVisible ? at : 0);
    }
  };

  const onKeyDown = (event: KeyboardEvent<HTMLInputElement>) => {
    switch (event.key) {
      case 'ArrowDown':
        event.preventDefault();
        if (!open) show();
        else setActive(Math.min(activeIndex + 1, items.length - 1));
        break;
      case 'ArrowUp':
        event.preventDefault();
        if (!open) show();
        else setActive(Math.max(activeIndex - 1, 0));
        break;
      case 'Home':
        if (open) {
          event.preventDefault();
          setActive(0);
        }
        break;
      case 'End':
        if (open) {
          event.preventDefault();
          setActive(items.length - 1);
        }
        break;
      case 'Enter':
        if (open) {
          event.preventDefault();
          choose(items[activeIndex]);
        }
        break;
      case 'Escape':
        if (open) {
          event.preventDefault();
          close();
        }
        break;
      case 'Tab':
        close();
        break;
    }
  };

  return (
    <div className="ui-combobox">
      <input
        {...aria}
        ref={inputRef}
        id={inputId}
        role="combobox"
        type="text"
        autoComplete="off"
        spellCheck={false}
        className="ui-combobox__input"
        aria-expanded={open}
        aria-controls={listId}
        aria-autocomplete="list"
        aria-activedescendant={open && items.length > 0 ? optionId(activeIndex) : undefined}
        disabled={disabled}
        placeholder={placeholder}
        value={open ? query : value}
        onChange={(e) => {
          if (!open) setOpen(true);
          setQuery(e.target.value);
          setActive(0);
        }}
        onClick={show}
        onBlur={close}
        onKeyDown={onKeyDown}
      />
      {open && (
        <ul id={listId} role="listbox" className="ui-combobox__list" aria-label="Opciones">
          {items.length === 0 && (
            <li role="presentation" className="ui-combobox__empty">
              Ninguna coincidencia.
            </li>
          )}
          {items.map((option, index) => (
            <li
              key={option.value}
              id={optionId(index)}
              role="option"
              aria-selected={option.value === value}
              className={`ui-combobox__option${index === activeIndex ? ' ui-combobox__option--active' : ''}`}
              // mousedown (no click): el input aún tiene el foco y su blur cerraría la lista antes de elegir.
              onMouseDown={(e) => {
                e.preventDefault();
                choose(option);
              }}
              onMouseMove={() => setActive(index)}
            >
              {option.label ?? option.value}
            </li>
          ))}
          {total > matches.length && (
            <li role="presentation" className="ui-combobox__more">
              {total - matches.length} más: sigue escribiendo para filtrar.
            </li>
          )}
        </ul>
      )}
    </div>
  );
}
