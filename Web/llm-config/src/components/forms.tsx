// Campos reutilizables: secretos, números, listas de textos, pares clave/valor y lista de modelos declarados.
import { useId, useState, type ReactNode } from "react";
import { useLabels } from "../context.tsx";
import { fmt } from "../labels.ts";
import { classifySecret, variableNameOf } from "../model/apiKey.ts";
import type { ModelRow, OptionRow } from "../model/types.ts";
import { SECRET_MASK } from "../protocol.ts";
import { Button, Field } from "./ui.tsx";

const BULLETS = "••••••••";

export interface SecretFieldProps {
  label: ReactNode;
  /** Nombre accesible (texto) para los botones. */
  name: string;
  value: string;
  onChange: (value: string) => void;
  required?: boolean;
  error?: string | null;
  hint?: ReactNode;
}

/**
 * Secreto (clave API u otra propiedad `x-secret`). Una referencia `${VARIABLE}` se ve en claro; la máscara del servidor se
 * muestra como «Valor guardado» sin revelar nada; cualquier otro valor se teclea en un campo de contraseña.
 */
export function SecretField({ label, name, value, onChange, required, error, hint }: SecretFieldProps) {
  const labels = useLabels();
  const [changing, setChanging] = useState(false);
  const kind = classifySecret(value);
  if (kind === "saved") {
    return (
      <Field label={label} required={required} error={error} hint={hint ?? labels.secretHintSaved} noLabelFor>
        {(c, meta) => (
          <div id={c.id} className="alc-secret" role="group" aria-labelledby={meta.labelId} aria-describedby={meta.describedBy}>
            <span className="alc-secret__saved">
              {labels.secretSaved} <span aria-hidden="true">{BULLETS}</span>
            </span>
            <Button
              size="sm"
              aria-label={fmt(labels.secretChangeAria, name)}
              onClick={() => {
                setChanging(true);
                onChange("");
              }}
            >
              {labels.secretChange}
            </Button>
          </div>
        )}
      </Field>
    );
  }
  const text =
    hint ?? (kind === "reference" ? fmt(labels.secretHintRef, variableNameOf(value)) : labels.secretHintNew);
  return (
    <Field label={label} required={required} error={error} hint={text}>
      {(c) => (
        <div className="alc-secret">
          <input
            {...c}
            type={kind === "reference" ? "text" : "password"}
            autoComplete="new-password"
            spellCheck={false}
            placeholder={labels.secretPlaceholder}
            value={value}
            onChange={(e) => onChange(e.target.value)}
          />
          {changing && (
            <Button
              size="sm"
              aria-label={fmt(labels.secretCancelAria, name)}
              onClick={() => {
                setChanging(false);
                onChange(SECRET_MASK);
              }}
            >
              {labels.cancel}
            </Button>
          )}
        </div>
      )}
    </Field>
  );
}

export interface NumberFieldProps {
  label: ReactNode;
  value: number | undefined;
  onChange: (value: number | undefined) => void;
  error?: string | null;
  hint?: ReactNode;
  min?: number;
  max?: number;
  step?: number | "any";
  placeholder?: string;
  required?: boolean;
}

/** Campo numérico opcional: vacío = «sin valor» (`undefined`). */
export function NumberField({ label, value, onChange, error, hint, min, max, step = "any", placeholder, required }: NumberFieldProps) {
  return (
    <Field label={label} error={error} hint={hint} required={required}>
      {(c) => (
        <input
          {...c}
          type="number"
          min={min}
          max={max}
          step={step}
          placeholder={placeholder}
          value={value ?? ""}
          onChange={(e) => onChange(e.target.value === "" ? undefined : Number(e.target.value))}
        />
      )}
    </Field>
  );
}

export interface TriStateFieldProps {
  label: ReactNode;
  value: boolean | undefined;
  onChange: (value: boolean | undefined) => void;
  hint?: ReactNode;
  unsetLabel: string;
}

/** Booleano opcional: sin valor / sí / no. */
export function TriStateField({ label, value, onChange, hint, unsetLabel }: TriStateFieldProps) {
  const labels = useLabels();
  const text = value === undefined ? "" : value ? "true" : "false";
  return (
    <Field label={label} hint={hint}>
      {(c) => (
        <select {...c} value={text} onChange={(e) => onChange(e.target.value === "" ? undefined : e.target.value === "true")}>
          <option value="">{unsetLabel}</option>
          <option value="true">{labels.yes}</option>
          <option value="false">{labels.no}</option>
        </select>
      )}
    </Field>
  );
}

export interface StringListEditorProps {
  label: string;
  hint?: ReactNode;
  items: string[];
  onChange: (items: string[]) => void;
}

export function StringListEditor({ label, hint, items, onChange }: StringListEditorProps) {
  const labels = useLabels();
  return (
    <fieldset className="alc-fieldset">
      <legend>{label}</legend>
      {hint && <p className="alc-hint">{hint}</p>}
      {items.map((item, i) => (
        <div key={i} className="alc-row">
          <input aria-label={fmt(labels.listItem, label, i + 1)} value={item} onChange={(e) => onChange(items.map((x, j) => (j === i ? e.target.value : x)))} />
          <Button size="sm" aria-label={`${labels.remove} ${label} ${i + 1}`} onClick={() => onChange(items.filter((_, j) => j !== i))}>
            {labels.remove}
          </Button>
        </div>
      ))}
      <Button size="sm" onClick={() => onChange([...items, ""])}>
        {labels.add}
      </Button>
    </fieldset>
  );
}

export interface KeyValueEditorProps {
  label: string;
  rows: OptionRow[];
  onChange: (rows: OptionRow[]) => void;
  errorOf?: (index: number) => string | null;
}

/** Opciones libres (`Inference.Options`): nombre y valor de texto (JSON si lo es). */
export function KeyValueEditor({ label, rows, onChange, errorOf }: KeyValueEditorProps) {
  const labels = useLabels();
  const uid = useId();
  return (
    <fieldset className="alc-fieldset">
      <legend>{label}</legend>
      <p className="alc-hint">{labels.optionValueHint}</p>
      {rows.map((row, i) => {
        const error = errorOf?.(i) ?? null;
        const errorId = `${uid}-opt-${i}-error`;
        return (
          <div key={i} className="alc-row">
            <input
              aria-label={`${label}: ${labels.optionKey} ${i + 1}`}
              aria-invalid={error ? true : undefined}
              aria-describedby={error ? errorId : undefined}
              placeholder={labels.optionKey}
              value={row.key}
              onChange={(e) => onChange(rows.map((r, j) => (j === i ? { ...r, key: e.target.value } : r)))}
            />
            <input
              aria-label={`${label}: ${labels.optionValue} ${i + 1}`}
              placeholder={labels.optionValue}
              value={row.value}
              onChange={(e) => onChange(rows.map((r, j) => (j === i ? { ...r, value: e.target.value } : r)))}
            />
            <Button size="sm" aria-label={`${labels.remove} ${label} ${i + 1}`} onClick={() => onChange(rows.filter((_, j) => j !== i))}>
              {labels.remove}
            </Button>
            {error && (
              <p id={errorId} className="alc-error" role="alert">
                {error}
              </p>
            )}
          </div>
        );
      })}
      <Button size="sm" onClick={() => onChange([...rows, { key: "", value: "" }])}>
        {labels.add}
      </Button>
    </fieldset>
  );
}

export interface ModelListEditorProps {
  models: ModelRow[];
  onChange: (models: ModelRow[]) => void;
  errorOf?: (field: string) => string | null;
}

const priceInput = (value: number | undefined, onChange: (v: number | undefined) => void, label: string, placeholder: string, a11y: { invalid: boolean; describedBy?: string }) => (
  <input
    type="number"
    min={0}
    step="any"
    aria-label={label}
    aria-invalid={a11y.invalid ? true : undefined}
    aria-describedby={a11y.invalid ? a11y.describedBy : undefined}
    placeholder={placeholder}
    value={value ?? ""}
    onChange={(e) => onChange(e.target.value === "" ? undefined : Number(e.target.value))}
  />
);

/** Modelos declarados del proveedor: nombre y precios por millón de tokens. */
export function ModelListEditor({ models, onChange, errorOf }: ModelListEditorProps) {
  const labels = useLabels();
  const uid = useId();
  const set = (i: number, patch: Partial<ModelRow>) => onChange(models.map((m, j) => (j === i ? { ...m, ...patch } : m)));
  return (
    <fieldset className="alc-fieldset">
      <legend>{labels.modelsDeclared}</legend>
      <p className="alc-hint">{labels.modelsDeclaredHint}</p>
      {models.length === 0 && <p className="alc-muted">{labels.noModels}</p>}
      {models.map((m, i) => {
        const nameError = errorOf?.(`${i}.name`) ?? null;
        const inError = errorOf?.(`${i}.inputPrice`) ?? null;
        const outError = errorOf?.(`${i}.outputPrice`) ?? null;
        const cachedError = errorOf?.(`${i}.cachedInputPrice`) ?? null;
        const error = nameError ?? inError ?? outError ?? cachedError;
        const errorId = `${uid}-model-${i}-error`;
        return (
          <div key={i} className="alc-row alc-row--model">
            <input
              aria-label={fmt(labels.modelName, i + 1)}
              aria-invalid={nameError ? true : undefined}
              aria-describedby={nameError ? errorId : undefined}
              value={m.name}
              onChange={(e) => set(i, { name: e.target.value })}
            />
            {priceInput(m.inputPrice, (v) => set(i, { inputPrice: v }), fmt(labels.modelInputPrice, i + 1), labels.priceIn, { invalid: !!inError, describedBy: errorId })}
            {priceInput(m.outputPrice, (v) => set(i, { outputPrice: v }), fmt(labels.modelOutputPrice, i + 1), labels.priceOut, { invalid: !!outError, describedBy: errorId })}
            {priceInput(m.cachedInputPrice, (v) => set(i, { cachedInputPrice: v }), fmt(labels.modelCachedPrice, i + 1), labels.priceCached, { invalid: !!cachedError, describedBy: errorId })}
            <Button size="sm" aria-label={`${labels.remove} ${labels.model} ${i + 1}`} onClick={() => onChange(models.filter((_, j) => j !== i))}>
              {labels.remove}
            </Button>
            {error && (
              <p id={errorId} className="alc-error" role="alert">
                {error}
              </p>
            )}
          </div>
        );
      })}
      <Button size="sm" onClick={() => onChange([...models, { name: "", extra: {} }])}>
        {labels.addModel}
      </Button>
    </fieldset>
  );
}
