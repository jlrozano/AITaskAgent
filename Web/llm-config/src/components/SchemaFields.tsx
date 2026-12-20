// Campos dirigidos por el esquema de un tipo de servicio: un control por propiedad según su tipo, y la sección de inferencia.
import { useState, type ReactNode } from "react";
import { useLabels } from "../context.tsx";
import { fmt } from "../labels.ts";
import { hiddenPaths, inferencePaths, propIssueField, readInferencePath, reasoningProps, writeInferencePath, type SchemaProp } from "../model/providerSchema.ts";
import type { InferenceModel, OptionRow } from "../model/types.ts";
import type { JsonValue } from "../protocol.ts";
import { KeyValueEditor, NumberField, SecretField, StringListEditor, TriStateField } from "./forms.tsx";
import { Field } from "./ui.tsx";

export interface SchemaFieldsProps {
  props: readonly SchemaProp[];
  read: (path: string) => JsonValue | undefined;
  /** `undefined` = quitar el valor. */
  write: (path: string, value: JsonValue | undefined) => void;
  errorOf?: (prop: SchemaProp) => string | null;
  /** Texto de «sin valor» en desplegables y booleanos: «(heredar)» en un perfil, «(por defecto)» en un proveedor. */
  unsetLabel?: string;
}

const show = (value: JsonValue | undefined): string => (value === undefined || value === null ? "" : typeof value === "string" ? value : JSON.stringify(value));

function hintOf(prop: SchemaProp, extra?: string): string | undefined {
  const parts = [prop.description, extra].filter((p): p is string => !!p);
  return parts.length > 0 ? parts.join(" ") : undefined;
}

/** Texto JSON de un valor que no es simple: se valida al teclear y solo se escribe si es JSON válido. */
function JsonField({ prop, value, onChange, error }: { prop: SchemaProp; value: JsonValue | undefined; onChange: (v: JsonValue | undefined) => void; error: string | null }) {
  const labels = useLabels();
  const [text, setText] = useState(() => (value === undefined ? "" : JSON.stringify(value, null, 2)));
  const [invalid, setInvalid] = useState<string | null>(null);
  return (
    <Field label={prop.key} required={prop.required} error={invalid ?? error} hint={hintOf(prop, labels.jsonHint)}>
      {(c) => (
        <textarea
          {...c}
          className="alc-mono"
          rows={3}
          spellCheck={false}
          value={text}
          onChange={(e) => {
            const next = e.target.value;
            setText(next);
            if (next.trim() === "") {
              setInvalid(null);
              onChange(undefined);
              return;
            }
            try {
              onChange(JSON.parse(next) as JsonValue);
              setInvalid(null);
            } catch {
              setInvalid(fmt(labels.jsonInvalid, prop.key));
            }
          }}
        />
      )}
    </Field>
  );
}

/**
 * Un campo por propiedad del esquema, según su tipo: secreto, texto, número, booleano, lista de textos, desplegable (`enum`) o
 * JSON. Se dibuja como fragmento, para que lo coloque quien llama (una rejilla `alc-grid`).
 */
export function SchemaFields({ props, read, write, errorOf, unsetLabel }: SchemaFieldsProps) {
  const labels = useLabels();
  const unset = unsetLabel ?? labels.unsetDefault;
  return (
    <>
      {props.map((prop) => {
        const value = read(prop.path);
        const error = errorOf?.(prop) ?? null;
        const placeholder = prop.defaultValue === undefined ? undefined : show(prop.defaultValue);
        if (prop.secret) {
          return (
            <SecretField key={prop.path} label={prop.key} name={prop.key} required={prop.required} error={error} hint={hintOf(prop)} value={typeof value === "string" ? value : ""} onChange={(v) => write(prop.path, v)} />
          );
        }
        if (prop.options) {
          const current = show(value);
          const known = prop.options.some((o) => show(o) === current);
          return (
            <Field key={prop.path} label={prop.key} required={prop.required} error={error} hint={hintOf(prop)}>
              {(c) => (
                <select {...c} value={current} onChange={(e) => write(prop.path, prop.options!.find((o) => show(o) === e.target.value))}>
                  <option value="">{prop.defaultValue === undefined ? unset : fmt(labels.unsetDefaultValue, show(prop.defaultValue))}</option>
                  {current !== "" && !known && <option value={current}>{fmt(labels.notInList, current)}</option>}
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
          case "number":
          case "integer":
            return (
              <NumberField
                key={prop.path}
                label={prop.key}
                required={prop.required}
                value={typeof value === "number" ? value : undefined}
                onChange={(v) => write(prop.path, v)}
                error={error}
                hint={hintOf(prop, typeof value === "string" ? fmt(labels.keptValue, value) : undefined)}
                min={prop.min}
                max={prop.max}
                step={prop.kind === "integer" ? 1 : "any"}
                placeholder={placeholder}
              />
            );
          case "boolean":
            return (
              <TriStateField
                key={prop.path}
                label={prop.key}
                value={typeof value === "boolean" ? value : undefined}
                onChange={(v) => write(prop.path, v)}
                hint={hintOf(prop, typeof value === "string" ? fmt(labels.keptValue, value) : prop.defaultValue === undefined ? undefined : fmt(labels.defaultIs, prop.defaultValue === true ? labels.yes : prop.defaultValue === false ? labels.no : show(prop.defaultValue)))}
                unsetLabel={unset}
              />
            );
          case "stringList":
            return (
              <div key={prop.path} className="alc-grid__wide">
                <StringListEditor label={prop.key} hint={hintOf(prop)} items={Array.isArray(value) ? value.filter((v): v is string => typeof v === "string") : []} onChange={(items) => write(prop.path, items)} />
              </div>
            );
          case "json":
            return <JsonField key={prop.path} prop={prop} value={value} onChange={(v) => write(prop.path, v)} error={error} />;
          default:
            return (
              <Field key={prop.path} label={prop.key} required={prop.required} error={error} hint={hintOf(prop)}>
                {(c) => <input {...c} value={typeof value === "string" ? value : show(value)} placeholder={placeholder} onChange={(e) => write(prop.path, e.target.value)} />}
              </Field>
            );
        }
      })}
    </>
  );
}

/**
 * La opción de razonamiento del servicio (`x-reasoning`), destacada: un desplegable con sus niveles cuyo «sin valor» dice lo que se
 * hereda. Sin niveles (valor libre) se dibuja con el control de su tipo, con la misma etiqueta.
 */
export function ReasoningField({ prop, label, value, inherited, unsetLabel, error, onChange }: {
  prop: SchemaProp;
  label: string;
  value: JsonValue | undefined;
  /** Lo que vale si aquí no se pone nada; `undefined` si no se sabe. */
  inherited?: JsonValue | undefined;
  unsetLabel: string;
  error: string | null;
  onChange: (value: JsonValue | undefined) => void;
}) {
  const labels = useLabels();
  const levels = prop.reasoning?.levels ?? [];
  const hint = [fmt(labels.reasoningHint, prop.key), prop.description].filter(Boolean).join(" ");
  if (levels.length === 0) {
    return <SchemaFields props={[{ ...prop, key: label, description: hint }]} read={() => value} write={(_p, v) => onChange(v)} errorOf={() => error} unsetLabel={unsetLabel} />;
  }
  const current = show(value);
  const known = levels.some((l) => show(l) === current);
  return (
    <Field label={label} error={error} hint={hint}>
      {(c) => (
        <select {...c} value={current} onChange={(e) => onChange(e.target.value === "" ? undefined : levels.find((l) => show(l) === e.target.value))}>
          <option value="">{inherited === undefined ? unsetLabel : fmt(labels.reasoningInherited, show(inherited))}</option>
          {current !== "" && !known && <option value={current}>{fmt(labels.notInList, current)}</option>}
          {levels.map((l) => (
            <option key={show(l)} value={show(l)}>
              {show(l)}
            </option>
          ))}
        </select>
      )}
    </Field>
  );
}

export interface SchemaInferenceFieldsetProps {
  /** Distingue los controles de varios editores en pantalla («perfil Writer», «proveedor X»). */
  scope: string;
  /** Propiedades de `Inference.*` y `Inference.Options.*` que se muestran; las de conexión se ignoran. */
  props: readonly SchemaProp[];
  value: InferenceModel;
  onChange: (value: InferenceModel) => void;
  /** Errores por campo (`prop.<Clave>`, `inference.options.<i>`). */
  errorOf?: (field: string) => string | null;
  /** El esquema admite opciones que no declara: se ofrece el editor libre de opciones. */
  allowFreeOptions: boolean;
  unsetLabel?: string;
  /** A quién no aplican los valores que se conservan sin mostrar. */
  ownerLabel: string;
  help?: ReactNode;
  /** Lo que se hereda en una ruta (`Inference.Options.reasoning_effort`) si aquí no tiene valor; se muestra en la opción de razonamiento. */
  inherited?: (path: string) => JsonValue | undefined;
}

/**
 * Parámetros de inferencia dirigidos por el esquema: los tipados de `Inference` y las opciones propias (`Inference.Options.*`)
 * como campos normales y, si el esquema no cierra la puerta, un editor libre para opciones extra. Lo que la configuración ya
 * trae y el esquema no declara se conserva sin tocar y se avisa de ello.
 */
export function SchemaInferenceFieldset({ scope, props, value, onChange, errorOf, allowFreeOptions, unsetLabel, ownerLabel, help, inherited }: SchemaInferenceFieldsetProps) {
  const labels = useLabels();
  // La opción de razonamiento sale arriba y no se repite en su lista.
  const reasoning = reasoningProps(props).filter((p) => p.section !== "connection");
  const typed = props.filter((p) => p.section === "inference" && !p.reasoning);
  const options = props.filter((p) => p.section === "options" && !p.reasoning);
  const shown = [...reasoning, ...typed, ...options];
  const optionKeys = new Set([...reasoning, ...options].filter((p) => p.section === "options").map((p) => p.path.slice("Inference.Options.".length).toLowerCase()));
  const hidden = hiddenPaths(inferencePaths(value), shown, allowFreeOptions);
  const errorFor = (prop: SchemaProp): string | null => errorOf?.(propIssueField(prop)) ?? null;
  const read = (path: string) => readInferencePath(value, path.slice("Inference.".length));
  const write = (path: string, v: JsonValue | undefined) => onChange(writeInferencePath(value, path.slice("Inference.".length), v));
  // Las filas libres son las que el esquema no declara; conservan su índice real para los errores.
  const free = value.options.map((row, index) => ({ row, index })).filter(({ row }) => !optionKeys.has(row.key.trim().toLowerCase()));
  const setFree = (rows: OptionRow[]) => {
    const declared = value.options.filter((row) => optionKeys.has(row.key.trim().toLowerCase()));
    onChange({ ...value, options: [...declared, ...rows] });
  };
  if (shown.length === 0 && !allowFreeOptions && hidden.length === 0) return null;
  return (
    <fieldset className="alc-fieldset alc-inference">
      <legend>{fmt(labels.inferenceLegend, scope)}</legend>
      {help && <p className="alc-hint">{help}</p>}
      {reasoning.length > 0 && (
        <div className="alc-grid alc-reasoning">
          {reasoning.map((p) => (
            <ReasoningField
              key={p.path}
              prop={p}
              label={reasoning.length > 1 ? fmt(labels.reasoningNamed, p.key) : labels.reasoning}
              value={read(p.path)}
              inherited={inherited?.(p.path) ?? p.defaultValue}
              unsetLabel={unsetLabel ?? labels.unsetDefault}
              error={errorFor(p)}
              onChange={(v) => write(p.path, v)}
            />
          ))}
        </div>
      )}
      {typed.length > 0 && (
        <div className="alc-grid">
          <SchemaFields props={typed} read={read} write={write} errorOf={errorFor} unsetLabel={unsetLabel} />
        </div>
      )}
      {options.length > 0 && (
        // Folded unless something in it is set or wrong: some services (claude-code) declare dozens of options.
        <details className="alc-options" open={options.some((p) => read(p.path) !== undefined || errorFor(p) !== null)}>
          <summary className="alc-sub">{fmt(labels.sectionOptionsCount, labels.sectionOptions, String(options.length))}</summary>
          <div className="alc-grid">
            <SchemaFields props={options} read={read} write={write} errorOf={errorFor} unsetLabel={unsetLabel} />
          </div>
        </details>
      )}
      {allowFreeOptions && (
        <KeyValueEditor label={options.length > 0 ? labels.otherOptions : labels.freeOptions} rows={free.map(({ row }) => row)} onChange={setFree} errorOf={(i) => (free[i] ? (errorOf?.(`inference.options.${free[i]!.index}`) ?? null) : null)} />
      )}
      {hidden.length > 0 && <p className="alc-muted">{fmt(labels.hiddenKept, ownerLabel, hidden.map((p) => p.replace(/^Inference\.(Options\.)?/, "")).join(", "))}</p>}
    </fieldset>
  );
}
