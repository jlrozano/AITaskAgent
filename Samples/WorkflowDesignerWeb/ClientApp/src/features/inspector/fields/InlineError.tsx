/** Mensaje de error local de un campo (parseo, rango). Se enlaza con el control por `id`. */
export function InlineError({ id, message }: { id: string; message: string | null }) {
  if (!message) return null;
  return (
    <p id={id} className="ui-field__error" role="alert">
      {message}
    </p>
  );
}

/** Une los ids de descripción del `Field` con el del error local. */
export function describedBy(base: string | undefined, errorId: string, hasError: boolean): string | undefined {
  return [base, hasError ? errorId : undefined].filter(Boolean).join(' ') || undefined;
}
