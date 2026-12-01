// Lenguajes del editor y sus comprobaciones locales: JSON (sintaxis y schema, sin servidor), YAML (nodos de error del árbol de sintaxis);
// C# y JavaScript se comprueban en el servidor (compilador de la unidad, ScriptSyntax) y llegan como `diagnostics`.
import { javascript } from '@codemirror/lang-javascript';
import { json } from '@codemirror/lang-json';
import { yaml } from '@codemirror/lang-yaml';
import { ensureSyntaxTree, indentUnit, StreamLanguage } from '@codemirror/language';
import { csharp } from '@codemirror/legacy-modes/mode/clike';
import { EditorState, type Extension } from '@codemirror/state';
import { Decoration, EditorView, MatchDecorator, ViewPlugin, type DecorationSet, type ViewUpdate } from '@codemirror/view';
import { lintJson, type SchemaNode } from './completion/jsonSchema';
import type { CodeLanguage, CodeRangeDiagnostic } from './types';

const csharpLanguage = StreamLanguage.define(csharp);

// `{{ … }}` de las plantillas, resaltado en el texto libre (prompts).
const templateMarks = new MatchDecorator({ regexp: /\{\{[^{}\n]*\}\}/g, decoration: Decoration.mark({ class: 'cm-template-expr' }) });
const templateHighlight = ViewPlugin.fromClass(
  class {
    decorations: DecorationSet;
    constructor(view: EditorView) {
      this.decorations = templateMarks.createDeco(view);
    }
    update(update: ViewUpdate) {
      this.decorations = templateMarks.updateDeco(update, this.decorations);
    }
  },
  { decorations: (v) => v.decorations },
);

/** Extensiones del lenguaje: gramática, sangría de 4 espacios en C# y 2 en el resto, ajuste de línea en el texto libre. */
export function languageExtension(language: CodeLanguage): Extension {
  switch (language) {
    case 'csharp':
      return [csharpLanguage, indentUnit.of('    ')];
    case 'javascript':
      return [javascript(), indentUnit.of('  ')];
    case 'json':
      return [json(), indentUnit.of('  ')];
    case 'yaml':
      return [yaml(), indentUnit.of('  ')];
    default:
      // Texto libre (prompts): sin cerrar comillas solas (molesta al escribir prosa); las llaves sí, para `{{ }}`.
      return [templateHighlight, EditorView.lineWrapping, indentUnit.of('  '), EditorState.languageData.of(() => [{ closeBrackets: { brackets: ['(', '[', '{'] } }])];
  }
}

/** Nodos de error del árbol de sintaxis (YAML): una marca por línea, con la primera posición rota. */
export function syntaxErrors(state: EditorState, message: string): CodeRangeDiagnostic[] {
  const tree = ensureSyntaxTree(state, state.doc.length, 200);
  if (!tree) return [];
  const out: CodeRangeDiagnostic[] = [];
  const lines = new Set<number>();
  tree.iterate({
    enter: (node) => {
      if (!node.type.isError) return;
      const line = state.doc.lineAt(node.from).number;
      if (lines.has(line)) return;
      lines.add(line);
      const to = node.to > node.from ? node.to : Math.min(state.doc.lineAt(node.from).to, node.from + 1);
      out.push({ from: node.from, to: Math.max(to, node.from), severity: 'error', message });
    },
  });
  return out;
}

/** Problemas que el editor detecta por sí mismo según el lenguaje. */
export function localDiagnostics(language: CodeLanguage, state: EditorState, schema?: SchemaNode | null): CodeRangeDiagnostic[] {
  if (language === 'json') return lintJson(state.doc.toString(), schema);
  if (language === 'yaml') return syntaxErrors(state, 'YAML no válido en este punto.');
  return [];
}
