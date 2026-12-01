// Carga perezosa de la implementación con CodeMirror (un trozo aparte del bundle, servido desde wwwroot: funciona sin red).
// Módulo propio para que los tests puedan sustituirlo (src/test/setup.ts lo deja sin resolver: los consumidores se prueban con el
// área de texto de respaldo, y CodeEditor.test.tsx carga el editor real).
import type { ComponentType } from 'react';
import type { CodeEditorProps } from './editorProps';

export type CodeMirrorComponent = ComponentType<CodeEditorProps & { autoFocus?: { anchor: number; head: number } | null }>;

export const loadCodeMirror = (): Promise<CodeMirrorComponent> => import('./CodeMirrorEditor').then((m) => m.default);
