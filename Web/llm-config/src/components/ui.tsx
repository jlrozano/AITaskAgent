// Piezas mínimas de interfaz del kit (sin librerías de UI). Clases con prefijo alc-.
import { useId, type ButtonHTMLAttributes, type ReactNode } from "react";

export const cx = (...parts: (string | false | null | undefined)[]): string => parts.filter(Boolean).join(" ");

export interface FieldControl {
  id: string;
  "aria-describedby"?: string;
  "aria-invalid"?: true;
  "aria-required"?: true;
}

export interface FieldProps {
  label: ReactNode;
  hint?: ReactNode;
  error?: string | null;
  required?: boolean;
  className?: string;
  /** El control no es un elemento de formulario (p. ej. un valor guardado en texto): la etiqueta no apunta a él, se enlaza con `labelId`. */
  noLabelFor?: boolean;
  children: (control: FieldControl, meta: { labelId: string; describedBy?: string }) => ReactNode;
}

/** Etiqueta + control + ayuda + error, con los atributos de accesibilidad ya cableados. */
export function Field({ label, hint, error, required, className, noLabelFor, children }: FieldProps) {
  const id = useId();
  const labelId = `${id}-label`;
  const hintId = `${id}-hint`;
  const errorId = `${id}-error`;
  const describedBy = [hint ? hintId : null, error ? errorId : null].filter(Boolean).join(" ");
  const control: FieldControl = { id };
  if (describedBy) control["aria-describedby"] = describedBy;
  if (error) control["aria-invalid"] = true;
  if (required) control["aria-required"] = true;
  return (
    <div className={cx("alc-field", className)}>
      {noLabelFor ? (
        <span id={labelId} className="alc-label">
          {label}
          {required && (
            <span className="alc-required" aria-hidden="true">
              {" *"}
            </span>
          )}
        </span>
      ) : (
        <label id={labelId} className="alc-label" htmlFor={id}>
          {label}
          {required && (
            <span className="alc-required" aria-hidden="true">
              {" *"}
            </span>
          )}
        </label>
      )}
      {children(control, { labelId, describedBy: describedBy || undefined })}
      {hint && (
        <p id={hintId} className="alc-hint">
          {hint}
        </p>
      )}
      {error && (
        <p id={errorId} className="alc-error" role="alert">
          {error}
        </p>
      )}
    </div>
  );
}

export interface ButtonProps extends ButtonHTMLAttributes<HTMLButtonElement> {
  variant?: "default" | "primary" | "danger" | "ghost";
  size?: "md" | "sm";
  busy?: boolean;
}

export function Button({ variant = "default", size = "md", busy, className, disabled, type = "button", ...rest }: ButtonProps) {
  return (
    <button
      type={type}
      className={cx("alc-btn", `alc-btn--${variant}`, size === "sm" && "alc-btn--sm", className)}
      disabled={disabled || busy}
      aria-busy={busy ? true : undefined}
      {...rest}
    />
  );
}

export interface TabsProps<T extends string> {
  tabs: readonly { id: T; label: string }[];
  value: T;
  onChange: (id: T) => void;
  label: string;
  idPrefix: string;
}

export const tabPanelProps = (idPrefix: string, value: string) => ({ role: "tabpanel", id: `${idPrefix}-panel-${value}`, "aria-labelledby": `${idPrefix}-tab-${value}` }) as const;

export function Tabs<T extends string>({ tabs, value, onChange, label, idPrefix }: TabsProps<T>) {
  return (
    <div className="alc-tabs" role="tablist" aria-label={label}>
      {tabs.map((t) => (
        <button
          key={t.id}
          type="button"
          role="tab"
          id={`${idPrefix}-tab-${t.id}`}
          aria-selected={t.id === value}
          aria-controls={`${idPrefix}-panel-${t.id}`}
          className="alc-tab"
          onClick={() => onChange(t.id)}
        >
          {t.label}
        </button>
      ))}
    </div>
  );
}

export interface EntityListItem {
  id: string;
  label: string;
  invalid?: boolean;
  /** Entrada que no es una entidad más (p. ej. los valores por defecto): se pinta distinta. */
  special?: boolean;
}

export interface EntityListProps {
  label: string;
  items: EntityListItem[];
  selectedId: string | null;
  onSelect: (id: string) => void;
  emptyText: string;
  unnamed: string;
  invalidText: string;
  footer?: ReactNode;
}

/** Lista maestra de un editor maestro/detalle. */
export function EntityList({ label, items, selectedId, onSelect, emptyText, unnamed, invalidText, footer }: EntityListProps) {
  return (
    <div className="alc-list">
      {items.length === 0 ? (
        <p className="alc-muted">{emptyText}</p>
      ) : (
        <ul aria-label={label}>
          {items.map((item) => (
            <li key={item.id}>
              <button type="button" className={cx("alc-list__item", item.special && "alc-list__item--special")} aria-pressed={item.id === selectedId} onClick={() => onSelect(item.id)}>
                {item.label || unnamed}
                {item.invalid && <span className="alc-list__flag">{invalidText}</span>}
              </button>
            </li>
          ))}
        </ul>
      )}
      {footer}
    </div>
  );
}
