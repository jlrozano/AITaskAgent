import { useLabels } from "../context.tsx";
import type { SaveStatus } from "../useLlmConfig.ts";
import type { ValidationResult } from "../protocol.ts";
import { Button } from "./ui.tsx";

export interface SaveBarProps {
  status: SaveStatus;
  error: string | null;
  conflict?: boolean;
  warnings?: string[];
  serverValidation?: ValidationResult | null;
  validating?: boolean;
  onSave: () => void;
  onDiscard: () => void;
  onValidate?: () => void;
  onReload?: () => void;
}

/** Estado del borrador y botones de guardar, descartar y validar en el servidor. */
export function SaveBar({ status, error, conflict, warnings = [], serverValidation, validating, onSave, onDiscard, onValidate, onReload }: SaveBarProps) {
  const labels = useLabels();
  const pending = status === "dirty" || status === "error";
  const text = { saved: labels.statusSaved, dirty: labels.statusDirty, saving: labels.statusSaving, error: labels.statusError }[status];
  return (
    <div className="alc-savebar">
      <div className="alc-row">
        <span className={`alc-status alc-status--${status}`} role="status" aria-label={labels.statusAria}>
          {text}
        </span>
        <Button variant="primary" size="sm" onClick={onSave} busy={status === "saving"} disabled={!pending}>
          {labels.save}
        </Button>
        <Button size="sm" onClick={onDiscard} disabled={!pending}>
          {labels.discard}
        </Button>
        {onValidate && (
          <Button size="sm" variant="ghost" onClick={onValidate} busy={validating}>
            {validating ? labels.validating : labels.validate}
          </Button>
        )}
        {conflict && onReload && (
          <Button size="sm" onClick={onReload}>
            {labels.reload}
          </Button>
        )}
      </div>
      {error && (
        <pre className="alc-error alc-savebar__error" role="alert">
          {error}
        </pre>
      )}
      {serverValidation && serverValidation.errors.length === 0 && serverValidation.warnings.length === 0 && <p className="alc-note">{labels.validationOk}</p>}
      {serverValidation && serverValidation.errors.length > 0 && (
        <div role="alert" className="alc-error">
          <p>{labels.serverErrors}</p>
          <ul>
            {serverValidation.errors.map((m, i) => (
              <li key={i}>{m}</li>
            ))}
          </ul>
        </div>
      )}
      {[...(serverValidation?.warnings ?? []), ...warnings].length > 0 && (
        <div className="alc-warn">
          <p>{labels.serverWarnings}</p>
          <ul>
            {[...(serverValidation?.warnings ?? []), ...warnings].map((m, i) => (
              <li key={i}>{m}</li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}
