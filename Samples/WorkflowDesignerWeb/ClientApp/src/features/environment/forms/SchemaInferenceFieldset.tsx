import type { ReactNode } from 'react';
import type { InferenceModel } from '../model/types';
import { hiddenPaths, inferenceIssueField, inferencePaths, readInferencePath, requiredIssueField, writeInferencePath, type SchemaProp } from '../model/providerSchema';
import { KeyValueEditor } from './KeyValueEditor';
import { SchemaFields } from './SchemaFields';

export interface SchemaInferenceFieldsetProps {
  /** Distingue los controles de varios editores en pantalla («perfil Writer», «proveedor X»). */
  scope: string;
  /** Propiedades de `Inference.*` que se muestran (las de `Inference.Options.*` van aparte, con título propio). Otras secciones se ignoran. */
  props: readonly SchemaProp[];
  value: InferenceModel;
  onChange: (value: InferenceModel) => void;
  /** Errores de la validación local por campo (`inference.temperature`, `prop.<clave>`, `inference.options.<i>`). */
  errorOf?: (field: string) => string | null;
  /** El esquema admite opciones que no declara: se ofrece el editor libre de opciones. */
  allowFreeOptions: boolean;
  unsetLabel?: string;
  /** A quién no aplican los valores que se conservan sin mostrar («este proveedor», «este servicio»). */
  ownerLabel: string;
  /** Texto de ayuda sobre la herencia (precedencia). */
  help?: ReactNode;
}

/**
 * Parámetros de inferencia dirigidos por el esquema del servicio: los tipados de `Inference` y las opciones propias
 * (`Inference.Options.*`) como campos normales, y, si el esquema no cierra la puerta, un editor libre para opciones extra. Lo que la
 * configuración ya trae y el esquema no declara se conserva sin tocar y se avisa de ello.
 */
export function SchemaInferenceFieldset({ scope, props, value, onChange, errorOf, allowFreeOptions, unsetLabel, ownerLabel, help }: SchemaInferenceFieldsetProps) {
  const typed = props.filter((p) => p.section === 'inference');
  const options = props.filter((p) => p.section === 'options');
  const shown = [...typed, ...options];
  const optionKeys = new Set(options.map((p) => p.path.slice('Inference.Options.'.length).toLowerCase()));
  const hidden = hiddenPaths(inferencePaths(value), shown, allowFreeOptions);
  const errorFor = (prop: SchemaProp): string | null => {
    const numeric = inferenceIssueField(prop);
    return (numeric ? errorOf?.(numeric) : null) ?? errorOf?.(requiredIssueField(prop)) ?? null;
  };
  // Las filas libres son las que el esquema no declara; conservan su índice real para los errores.
  const free = value.options.map((row, index) => ({ row, index })).filter(({ row }) => !optionKeys.has(row.key.trim().toLowerCase()));
  const setFree = (rows: { key: string; value: string }[]) => {
    const declared = value.options.filter((row) => optionKeys.has(row.key.trim().toLowerCase()));
    onChange({ ...value, options: [...declared, ...rows] });
  };
  if (shown.length === 0 && !allowFreeOptions && hidden.length === 0) return null;
  return (
    <fieldset className="env-inference">
      <legend>Inferencia ({scope})</legend>
      {help && <p className="ui-field__hint">{help}</p>}
      {typed.length > 0 && (
        <div className="env-grid">
          <SchemaFields
            props={typed}
            read={(path) => readInferencePath(value, path.slice('Inference.'.length))}
            write={(path, v) => onChange(writeInferencePath(value, path.slice('Inference.'.length), v))}
            errorOf={errorFor}
            unsetLabel={unsetLabel}
          />
        </div>
      )}
      {options.length > 0 && (
        <>
          <p className="env-inference__sub">Opciones del servicio</p>
          <div className="env-grid">
            <SchemaFields
              props={options}
              read={(path) => readInferencePath(value, path.slice('Inference.'.length))}
              write={(path, v) => onChange(writeInferencePath(value, path.slice('Inference.'.length), v))}
              errorOf={errorFor}
              unsetLabel={unsetLabel}
            />
          </div>
        </>
      )}
      {allowFreeOptions && (
        <KeyValueEditor
          label={options.length > 0 ? 'Otras opciones' : 'Opciones'}
          rows={free.map(({ row }) => row)}
          onChange={setFree}
          errorOf={(i) => (free[i] ? (errorOf?.(`inference.options.${free[i]!.index}`) ?? null) : null)}
        />
      )}
      {hidden.length > 0 && (
        <p className="muted env-inference__hidden">
          Se conservan sin mostrar, porque no aplican a {ownerLabel}: {hidden.map((p) => p.replace(/^Inference\.(Options\.)?/, '')).join(', ')}.
        </p>
      )}
    </fieldset>
  );
}
