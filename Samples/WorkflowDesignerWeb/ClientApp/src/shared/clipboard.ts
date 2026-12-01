// Copiar al portapapeles sin romper cuando no hay permiso o contexto seguro (devuelve si se pudo).
export async function copyText(text: string): Promise<boolean> {
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    return false;
  }
}
