import { useLabels } from "../context.tsx";
import { fmt } from "../labels.ts";
import type { EnvModel, FallbackRow } from "../model/types.ts";
import { ModelPicker } from "./ModelPicker.tsx";
import { Button } from "./ui.tsx";

export interface FallbackListEditorProps {
  label: string;
  model: EnvModel;
  rows: FallbackRow[];
  onChange: (rows: FallbackRow[]) => void;
  /** Error de un campo de una fila: `0.provider`, `1.model`. */
  errorOf?: (field: string) => string | null;
}

/** Lista ordenada de pares proveedor + modelo (fallbacks de un perfil o globales). */
export function FallbackListEditor({ label, model, rows, onChange, errorOf }: FallbackListEditorProps) {
  const labels = useLabels();
  return (
    <fieldset className="alc-fieldset">
      <legend>{label}</legend>
      {rows.length === 0 && <p className="alc-muted">{labels.noFallbacks}</p>}
      {rows.map((row, i) => (
        <div key={i} className="alc-fallback">
          <p className="alc-sub">{fmt(labels.fallbackItem, i + 1)}</p>
          <ModelPicker
            model={model}
            value={row}
            errors={{ provider: errorOf?.(`${i}.provider`), model: errorOf?.(`${i}.model`) }}
            onChange={(v) => onChange(rows.map((r, j) => (j === i ? { ...r, ...v } : r)))}
          />
          <Button size="sm" aria-label={`${labels.remove} ${fmt(labels.fallbackItem, i + 1)}`} onClick={() => onChange(rows.filter((_, j) => j !== i))}>
            {labels.remove}
          </Button>
        </div>
      ))}
      <Button size="sm" onClick={() => onChange([...rows, { provider: model.providers[0]?.name ?? "", model: "", extra: {} }])}>
        {labels.addFallback}
      </Button>
    </fieldset>
  );
}
