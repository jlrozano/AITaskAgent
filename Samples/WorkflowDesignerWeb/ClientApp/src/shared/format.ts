// Formato de fechas para las listas.

/** Fecha y hora cortas en castellano; lo que no es una fecha ISO se devuelve tal cual. */
export function formatUpdatedAt(iso: string): string {
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return iso;
  return date.toLocaleString('es-ES', { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' });
}
