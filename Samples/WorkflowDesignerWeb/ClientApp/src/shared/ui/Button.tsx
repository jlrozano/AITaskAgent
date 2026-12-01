import type { ButtonHTMLAttributes } from 'react';

export type ButtonVariant = 'primary' | 'secondary' | 'ghost' | 'danger';

export interface ButtonProps extends ButtonHTMLAttributes<HTMLButtonElement> {
  variant?: ButtonVariant;
  size?: 'sm' | 'md';
  /** Muestra el estado ocupado (aria-busy) y deshabilita el botón. */
  busy?: boolean;
}

/** Botón base. `type="button"` por defecto para que nunca envíe un formulario sin querer. */
export function Button({ variant = 'secondary', size = 'md', busy = false, className, disabled, type = 'button', ...rest }: ButtonProps) {
  const classes = ['ui-button', `ui-button--${variant}`, `ui-button--${size}`, className].filter(Boolean).join(' ');
  return <button {...rest} type={type} className={classes} disabled={disabled || busy} aria-busy={busy || undefined} />;
}
