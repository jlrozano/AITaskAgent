// Asas de los editores CodeMirror montados, por su elemento: así `revealLine` (en el bundle principal) los mueve sin importar CodeMirror.
export interface EditorHandle {
  reveal(line: number, options: { column?: number; selectToEnd?: boolean; focus?: boolean }): void;
}

export const editorHandles = new WeakMap<Element, EditorHandle>();
