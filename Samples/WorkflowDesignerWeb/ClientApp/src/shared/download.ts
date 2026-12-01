// Descarga de un fichero (enlace temporal con Blob). Devuelven false si el entorno no lo permite.

export function downloadBlob(fileName: string, blob: Blob): boolean {
  try {
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = fileName;
    document.body.appendChild(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 0);
    return true;
  } catch {
    return false;
  }
}

export function downloadText(fileName: string, text: string, mime = 'text/yaml'): boolean {
  return downloadBlob(fileName, new Blob([text], { type: `${mime};charset=utf-8` }));
}
