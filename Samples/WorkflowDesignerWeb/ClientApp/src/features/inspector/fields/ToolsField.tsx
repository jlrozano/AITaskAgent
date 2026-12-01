import { useState } from 'react';
import type { ToolDto } from '../../../api/types';
import { Button } from '../../../shared/ui';
import type { FieldInputProps } from './types';

interface ToolGroup {
  source: string;
  tools: ToolDto[];
}

/** Tools agrupadas por origen (`FileTools`, `Mcp:<servidor>`), en el orden en que llegan. */
export function groupTools(tools: readonly ToolDto[]): ToolGroup[] {
  const groups = new Map<string, ToolDto[]>();
  for (const tool of tools) groups.set(tool.source, [...(groups.get(tool.source) ?? []), tool]);
  return [...groups].map(([source, list]) => ({ source, tools: list }));
}

const SHORT_LIMIT = 110;

/** Primera línea o frase de la descripción (con tope de longitud); `truncated` indica que hay más texto. */
export function shortDescription(text: string): { short: string; truncated: boolean } {
  const trimmed = text.trim();
  const firstLine = trimmed.split(/\r?\n/, 1)[0]!.trim();
  const sentence = /^(.+?[.!?])(\s|$)/.exec(firstLine)?.[1] ?? firstLine;
  const cut = sentence.length > SHORT_LIMIT ? `${sentence.slice(0, SHORT_LIMIT).trimEnd()}…` : sentence;
  return { short: cut, truncated: cut !== trimmed };
}

/** Descripción de una tool: solo la primera línea o frase, con «más» que despliega el resto. */
export function ToolDescription({ text }: { text: string }) {
  const [open, setOpen] = useState(false);
  const { short, truncated } = shortDescription(text);
  return (
    <span className="inspector-tools__desc">
      {open || !truncated ? text : short}
      {truncated && (
        <>
          {' '}
          <button type="button" className="inspector-tools__more" aria-expanded={open} onClick={() => setOpen(!open)}>
            {open ? 'menos' : 'más'}
          </button>
        </>
      )}
    </span>
  );
}

/**
 * El nombre cualificado de una tool (`<origen>:<nombre>`), que siempre vale en `tools`. Una tool tapada por otra del mismo nombre solo se
 * ofrece con él (`name` ya es el cualificado): se avisa de por qué.
 */
export function ToolQualifiedName({ tool }: { tool: ToolDto }) {
  if (!tool.qualifiedName) return null;
  if (tool.qualifiedName === tool.name) {
    return <span className="inspector-tools__qname">Otra tool tiene el mismo nombre y gana el nombre a secas; esta se pide por el cualificado.</span>;
  }
  return (
    <span className="inspector-tools__qname" title="También vale en tools: este nombre no es ambiguo">
      también: <code>{tool.qualifiedName}</code>
    </span>
  );
}

/**
 * Selector múltiple de tools del entorno (`x-editor: 'tools'`). Un nombre que el documento ya tenía y que el entorno
 * no ofrece se muestra marcado como «no disponible» y se conserva hasta que se desmarque. Sin ninguna, quita la propiedad.
 */
export function ToolsField({ descriptor, value, onChange, control, context }: FieldInputProps) {
  const selected = Array.isArray(value) ? value.filter((v): v is string => typeof v === 'string') : [];
  const available = new Set(context.tools.map((t) => t.name));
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
      {context.toolsTrust && (
        <p className="muted" role="note">
          {context.toolsTrust.message ?? 'Confía en el paquete para ver las tools.'}{' '}
          {context.toolsTrust.onTrust && (
            <Button size="sm" onClick={context.toolsTrust.onTrust}>
              Confiar…
            </Button>
          )}
        </p>
      )}
      {!context.toolsTrust && context.tools.length === 0 && missing.length === 0 && (
        <p className="muted">No hay tools disponibles. Actívalas en Configuración → Herramientas.</p>
      )}
      {groupTools(context.tools).map((group) => (
        <fieldset key={group.source} className="inspector-tools__group">
          <legend>{group.source}</legend>
          {group.tools.map((tool) => (
            <label key={tool.name} className="inspector-tools__item">
              <input
                id={idFor()}
                type="checkbox"
                aria-label={tool.name}
                checked={selected.includes(tool.name)}
                onChange={(e) => toggle(tool.name, e.target.checked)}
              />
              <span className="inspector-tools__name">{tool.name}</span>
              <ToolQualifiedName tool={tool} />
              {tool.description && <ToolDescription text={tool.description} />}
            </label>
          ))}
        </fieldset>
      ))}
      {missing.length > 0 && (
        <fieldset className="inspector-tools__group inspector-tools__group--missing">
          <legend>No disponibles</legend>
          {missing.map((name) => (
            <label key={name} className="inspector-tools__item">
              <input id={idFor()} type="checkbox" aria-label={`${name} (no disponible)`} checked onChange={() => toggle(name, false)} />
              <span className="inspector-tools__name">{name}</span>
              <span className="inspector-tools__desc">No está en el entorno actual; se conserva en el documento hasta que lo quites.</span>
            </label>
          ))}
        </fieldset>
      )}
    </div>
  );
}
