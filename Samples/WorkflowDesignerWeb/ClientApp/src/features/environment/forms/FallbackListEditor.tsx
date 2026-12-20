import { Button } from '../../../shared/ui';
import type { EnvModel, FallbackRow } from '../model/types';
import { ProviderModelPicker } from './ProviderModelPicker';

export interface FallbackListEditorProps {
  /** Nombre del grupo («Fallbacks del perfil Writer», «Fallbacks globales»). */
  label: string;
  model: EnvModel;
  rows: FallbackRow[];
  onChange: (rows: FallbackRow[]) => void;
  /** Error de `<i>.provider` / `<i>.model`. */
  errorOf?: (field: string) => string | null;
}

/** Lista ordenada de pares proveedor/modelo a los que se cae si falla el principal. */
export function FallbackListEditor({ label, model, rows, onChange, errorOf }: FallbackListEditorProps) {
  return (
    <fieldset className="env-fallbacks">
      <legend>{label}</legend>
      {rows.map((row, i) => (
        <div className="env-fallbacks__row" key={i}>
          <ProviderModelPicker
            model={model}
            value={row}
            labels={{ provider: `Proveedor de «${label}» ${i + 1}`, model: `Modelo de «${label}» ${i + 1}` }}
            errors={{ provider: errorOf?.(`${i}.provider`), model: errorOf?.(`${i}.model`) }}
            onChange={(value) => onChange(rows.map((r, j) => (j === i ? { ...r, ...value } : r)))}
          />
          <Button size="sm" variant="ghost" aria-label={`Quitar de «${label}» ${i + 1}`} onClick={() => onChange(rows.filter((_, j) => j !== i))}>
            Quitar
          </Button>
        </div>
      ))}
      <Button size="sm" onClick={() => onChange([...rows, { provider: model.providers[0]?.name ?? '', model: model.providers[0]?.models[0]?.name ?? '', extra: {} }])}>
        Añadir a «{label}»
      </Button>
    </fieldset>
  );
}
