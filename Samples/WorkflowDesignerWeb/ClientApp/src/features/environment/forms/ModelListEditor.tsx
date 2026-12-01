import { useState } from 'react';
import type { ProviderModelDto } from '../../../api/types';
import { Button, Combobox, Field } from '../../../shared/ui';
import { rowFromListing } from '../model/environmentOps';
import { describeSource, listedOptionLabel, type ListingSource } from '../model/listing';
import type { ModelRow } from '../model/types';
import { NumberField } from './NumberField';

export interface ModelListEditorProps {
  models: ModelRow[];
  onChange: (models: ModelRow[]) => void;
  /** Error de un campo (`<i>.name`, `<i>.inputPrice`…). */
  errorOf?: (field: string) => string | null;
  /** Permite añadir una fila en blanco y escribir el nombre (el servicio admite modelos que el listado no trae); por defecto sí. */
  allowBlank?: boolean;
  /** Añadir desde el listado del proveedor; ausente = el servicio no sabe listar. */
  picker?: ModelPicker;
}

export interface ModelPicker {
  /** Último listado consultado (vacío si aún no se ha consultado). */
  models: readonly ProviderModelDto[];
  source?: ListingSource;
  busy: boolean;
  /** Ausente: no se puede consultar desde aquí (la configuración no es de un paquete). */
  onQuery?: () => void;
  /** Por qué no se puede consultar ahora; null si se puede. */
  disabledReason: string | null;
  error: string | null;
}

/** A partir de este número de modelos aparece el filtro (la lista de un proveedor como OpenRouter tiene cientos). */
const FILTER_FROM = 12;
/** Filas que se dibujan a la vez; el resto se alcanza filtrando. */
const MAX_ROWS = 40;

/** Modelos del proveedor con sus precios por millón de tokens (solo alimentan el cálculo de coste). */
export function ModelListEditor({ models, onChange, errorOf, allowBlank = true, picker }: ModelListEditorProps) {
  const [filter, setFilter] = useState('');
  const set = (index: number, patch: Partial<ModelRow>) => onChange(models.map((m, i) => (i === index ? { ...m, ...patch } : m)));
  const words = filter.toLowerCase().split(/\s+/).filter(Boolean);
  // Las filas conservan su índice real: los errores y los cambios van por él.
  const matching = models.map((model, index) => ({ model, index })).filter(({ model }) => words.every((w) => model.name.toLowerCase().includes(w)));
  const rows = matching.slice(0, MAX_ROWS);
  const declared = new Set(models.map((m) => m.name.toLowerCase()));
  const pickable = (picker?.models ?? []).filter((m) => !declared.has(m.name.toLowerCase()));
  const options = pickable.map((m) => ({ value: m.name, label: listedOptionLabel(m) }));
  return (
    <fieldset className="env-models">
      <legend>Modelos y precios (por millón de tokens)</legend>
      {models.length >= FILTER_FROM && (
        <label className="env-models__filter">
          <span className="ui-field__label">Filtrar modelos</span>
          <input value={filter} placeholder={`${models.length} modelos`} onChange={(e) => setFilter(e.target.value)} />
        </label>
      )}
      {rows.map(({ model, index: i }) => {
        const n = i + 1;
        const nameError = errorOf?.(`${i}.name`) ?? null;
        return (
          <div className="env-models__row" key={i}>
            <label className="env-models__name">
              <span className="ui-field__label">Nombre del modelo {n}</span>
              <input
                value={model.name}
                aria-invalid={nameError ? true : undefined}
                aria-describedby={nameError ? `model-${i}-error` : undefined}
                onChange={(e) => set(i, { name: e.target.value })}
              />
            </label>
            <NumberField label={`Entrada ${n}`} value={model.inputPrice} onChange={(v) => set(i, { inputPrice: v })} error={errorOf?.(`${i}.inputPrice`)} min={0} />
            <NumberField label={`Salida ${n}`} value={model.outputPrice} onChange={(v) => set(i, { outputPrice: v })} error={errorOf?.(`${i}.outputPrice`)} min={0} />
            <NumberField
              label={`Entrada en caché ${n}`}
              value={model.cachedInputPrice}
              onChange={(v) => set(i, { cachedInputPrice: v })}
              error={errorOf?.(`${i}.cachedInputPrice`)}
              hint="Vacío = precio de entrada."
              min={0}
            />
            <Button size="sm" variant="ghost" aria-label={`Quitar modelo ${n}`} onClick={() => onChange(models.filter((_, j) => j !== i))}>
              Quitar
            </Button>
            {nameError && (
              <p id={`model-${i}-error`} className="ui-field__error" role="alert">
                {nameError}
              </p>
            )}
          </div>
        );
      })}
      {matching.length > rows.length && <p className="muted">{matching.length - rows.length} modelos más: escribe en el filtro para encontrarlos.</p>}
      {words.length > 0 && matching.length === 0 && <p className="muted">Ningún modelo coincide con el filtro.</p>}
      {picker && (
        <div className="env-models__picker">
          {picker.models.length > 0 && (
            <Field
              label="Añadir desde el listado del proveedor"
              hint={
                picker.models.length > 0
                  ? `${picker.models.length} modelos (${picker.source ? describeSource(picker.source) : 'consulta anterior'}); ${pickable.length} sin añadir. Al elegir uno se copian sus precios, si el listado los trae.`
                  : undefined
              }
            >
              {(c) => (
                <Combobox
                  {...c}
                  options={options}
                  value=""
                  placeholder={pickable.length > 0 ? '(elige un modelo para añadirlo)' : '(no queda ninguno por añadir)'}
                  onChange={(name) => {
                    const listed = picker.models.find((m) => m.name === name);
                    if (listed) onChange([...models, rowFromListing(listed)]);
                  }}
                />
              )}
            </Field>
          )}
          {picker.onQuery && (
            <Button size="sm" busy={picker.busy} disabled={picker.disabledReason !== null} title={picker.disabledReason ?? undefined} onClick={picker.onQuery}>
              {picker.models.length > 0 ? 'Volver a consultar modelos' : 'Consultar modelos'}
            </Button>
          )}
        </div>
      )}
      {picker?.error && (
        <p className="ui-field__error" role="alert">
          {picker.error}
        </p>
      )}
      {allowBlank && (
        <Button size="sm" onClick={() => onChange([...models, { name: '', extra: {} }])}>
          Añadir modelo
        </Button>
      )}
    </fieldset>
  );
}
