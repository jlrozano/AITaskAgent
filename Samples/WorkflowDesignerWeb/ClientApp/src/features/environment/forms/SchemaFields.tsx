import { useState } from 'react';
import type { JsonValue } from '../../../api/types';
import { Field } from '../../../shared/ui';
import type { SchemaProp } from '../model/providerSchema';
import { NumberField, TriStateField } from './NumberField';
import { StringListEditor } from './StringListEditor';

export interface SchemaFieldsProps {
  props: readonly SchemaProp[];
  read: (path: string) => JsonValue | undefined;
  /** `undefined` = quitar el valor. */
  write: (path: string, value: JsonValue | undefined) => void;
  errorOf?: (prop: SchemaProp) => string | null;
  /** Texto de «sin valor» en listas y booleanos: «Heredar» en un perfil, «(por defecto)» en un proveedor. */
  unsetLabel?: string;
}

const show = (value: JsonValue | undefined): string => (value === undefined || value === null ? '' : typeof value === 'string' ? value : JSON.stringify(value));

function hintOf(prop: SchemaProp, extra?: string): string | undefined {
  const parts = [prop.description, extra].filter((p): p is string => !!p);
  return parts.length > 0 ? parts.join(' ') : undefined;
}

/** Texto JSON de un valor que no es simple (objeto, lista de otra cosa): se valida al teclear y solo se escribe si es JSON válido. */
function JsonField({ prop, value, onChange, error }: { prop: SchemaProp; value: JsonValue | undefined; onChange: (value: JsonValue | undefined) => void; error: string | null }) {
  const [text, setText] = useState(() => (value === undefined ? '' : JSON.stringify(value, null, 2)));
  const [invalid, setInvalid] = useState<string | null>(null);
  return (
    <Field label={prop.key} required={prop.required} error={invalid ?? error} hint={hintOf(prop, 'JSON.')}>
      {(c) => (
        <textarea
          {...c}
          rows={3}
          spellCheck={false}
          value={text}
          onChange={(e) => {
            const next = e.target.value;
            setText(next);
            if (next.trim() === '') {
              setInvalid(null);
              onChange(undefined);
              return;
            }
            try {
              onChange(JSON.parse(next) as JsonValue);
              setInvalid(null);
            } catch {
              setInvalid(`«${prop.key}» no es JSON válido: no se guarda hasta que lo sea.`);
            }
          }}
        />
      )}
    </Field>
  );
}

/**
 * Un campo por propiedad del esquema, según su tipo: texto, número, booleano, lista de textos, desplegable (`enum`) o JSON. Se
 * dibuja como fragmento, para que lo coloque quien llama (una rejilla `env-grid`). Los valores van y vienen por `x-path`.
 */
export function SchemaFields({ props, read, write, errorOf, unsetLabel = '(por defecto)' }: SchemaFieldsProps) {
  return (
    <>
      {props.map((prop) => {
        const value = read(prop.path);
        const error = errorOf?.(prop) ?? null;
        const defaultText = prop.defaultValue === undefined ? undefined : `Por defecto: ${show(prop.defaultValue)}.`;
        const placeholder = prop.defaultValue === undefined ? undefined : show(prop.defaultValue);
        if (prop.options) {
          const current = show(value);
          const known = prop.options.some((o) => show(o) === current);
          return (
            <Field key={prop.path} label={prop.key} required={prop.required} error={error} hint={hintOf(prop)}>
              {(c) => (
                <select
                  {...c}
                  value={current}
                  onChange={(e) => write(prop.path, prop.options!.find((o) => show(o) === e.target.value))}
                >
                  <option value="">{prop.defaultValue === undefined ? unsetLabel : `${unsetLabel}: ${show(prop.defaultValue)}`}</option>
                  {current !== '' && !known && <option value={current}>{`${current} (no está en la lista)`}</option>}
                  {prop.options!.map((o) => (
                    <option key={show(o)} value={show(o)}>
                      {show(o)}
                    </option>
                  ))}
                </select>
              )}
            </Field>
          );
        }
        switch (prop.kind) {
          case 'number':
          case 'integer':
            return (
              <NumberField
                key={prop.path}
                label={prop.key}
                required={prop.required}
                value={typeof value === 'number' ? value : undefined}
                onChange={(v) => write(prop.path, v)}
                error={error}
                hint={hintOf(prop)}
                min={prop.min}
                step={prop.kind === 'integer' ? 1 : 'any'}
                placeholder={placeholder}
              />
            );
          case 'boolean':
            return (
              <TriStateField
                key={prop.path}
                label={prop.key}
                value={typeof value === 'boolean' ? value : undefined}
                onChange={(v) => write(prop.path, v)}
                hint={hintOf(prop, defaultText?.replace('true', 'sí').replace('false', 'no'))}
                unsetLabel={unsetLabel}
              />
            );
          case 'stringList':
            return (
              <div key={prop.path} className="env-grid__wide">
                <StringListEditor
                  label={prop.key}
                  hint={hintOf(prop)}
                  items={Array.isArray(value) ? value.filter((v): v is string => typeof v === 'string') : []}
                  onChange={(items) => write(prop.path, items)}
                />
              </div>
            );
          case 'json':
            return <JsonField key={prop.path} prop={prop} value={value} onChange={(v) => write(prop.path, v)} error={error} />;
          default:
            return (
              <Field key={prop.path} label={prop.key} required={prop.required} error={error} hint={hintOf(prop)}>
                {(c) => (
                  <input
                    {...c}
                    type={prop.secret ? 'password' : 'text'}
                    autoComplete={prop.secret ? 'new-password' : undefined}
                    spellCheck={false}
                    placeholder={placeholder}
                    value={typeof value === 'string' ? value : show(value)}
                    onChange={(e) => write(prop.path, e.target.value)}
                  />
                )}
              </Field>
            );
        }
      })}
    </>
  );
}
