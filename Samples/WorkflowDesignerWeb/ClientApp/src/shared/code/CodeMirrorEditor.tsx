// Implementación del editor sobre CodeMirror 6. Se carga aparte (import dinámico desde `CodeEditor`), así el resto de la aplicación no
// paga su tamaño hasta que se abre un editor. Teclado: Tab sangra; Escape y luego Tab (en 2 s) saca el foco del editor (no lo atrapa);
// Ctrl+Espacio pide propuestas; Ctrl+F busca; F8 / Mayús+F8 recorren los problemas.
import { autocompletion, closeBrackets, closeBracketsKeymap, completionKeymap, completionStatus, closeCompletion, snippetCompletion, type Completion, type CompletionContext, type CompletionResult } from '@codemirror/autocomplete';
import { defaultKeymap, history, historyKeymap, indentWithTab } from '@codemirror/commands';
import { bracketMatching, foldGutter, foldKeymap, indentOnInput, syntaxHighlighting } from '@codemirror/language';
import { forceLinting, linter, lintGutter, lintKeymap, type Diagnostic } from '@codemirror/lint';
import { highlightSelectionMatches, searchKeymap } from '@codemirror/search';
import { Compartment, EditorState, type Extension } from '@codemirror/state';
import { drawSelection, EditorView, highlightActiveLine, placeholder as placeholderText, highlightActiveLineGutter, highlightSpecialChars, keymap, lineNumbers } from '@codemirror/view';
import { useEffect, useLayoutEffect, useRef } from 'react';
import { languageExtension, localDiagnostics } from './cmLanguages';
import { jsonSchemaCompletionSource, type SchemaNode } from './completion/jsonSchema';
import { editorTheme, highlightStyle, readOnlyTheme } from './cmTheme';
import type { CodeEditorProps } from './editorProps';
import { editorHandles } from './registry';
import { offsetOf, toRange, type CodeCompletion, type CodeCompletionSource } from './types';

const LINE_HEIGHT_EM = 1.5;

function toCmCompletion(c: CodeCompletion): Completion {
  const base: Completion = { label: c.label, type: c.type, detail: c.detail, info: c.info, boost: c.boost };
  if (c.snippet) return snippetCompletion(c.snippet, base);
  return c.apply ? { ...base, apply: c.apply } : base;
}

// CodeMirror reconoce cada fuente por identidad: la misma fuente propia tiene que dar siempre la misma función adaptada.
const adapted = new WeakMap<CodeCompletionSource, (context: CompletionContext) => Promise<CompletionResult | null>>();

/** Adapta una fuente propia (texto + posición) a una de CodeMirror. Los consumidores memorizan sus fuentes (useMemo). */
function adapt(source: CodeCompletionSource) {
  let known = adapted.get(source);
  if (!known) adapted.set(source, (known = adaptNew(source)));
  return known;
}

function adaptNew(source: CodeCompletionSource) {
  return async (context: CompletionContext): Promise<CompletionResult | null> => {
    const controller = new AbortController();
    context.addEventListener('abort', () => controller.abort(), { onDocChange: true });
    const result = await source({ text: context.state.doc.toString(), pos: context.pos, explicit: context.explicit, signal: controller.signal });
    if (!result || controller.signal.aborted) return null;
    return { from: result.from, to: result.to, options: result.options.map(toCmCompletion), validFor: result.validFor, ...(result.filter === false ? { filter: false } : {}) };
  };
}

// La fuente de un JSON guiado por schema, una por schema (misma identidad mientras el schema no cambia).
const schemaSources = new WeakMap<SchemaNode, CodeCompletionSource>();

/** Las fuentes propias más, en JSON con schema, la que propone claves y valores del schema. */
function sourcesOf(current: Live): readonly CodeCompletionSource[] {
  const { language, jsonSchema } = current.props;
  if (language !== 'json' || !jsonSchema) return current.completions;
  let source = schemaSources.get(jsonSchema);
  if (!source) schemaSources.set(jsonSchema, (source = jsonSchemaCompletionSource(jsonSchema)));
  return [...current.completions, source];
}

interface Live {
  onChange?: (next: string) => void;
  onBlur?: () => void;
  completions: readonly CodeCompletionSource[];
  props: CodeEditorProps;
}

export default function CodeMirrorEditor(props: CodeEditorProps & { autoFocus?: { anchor: number; head: number } | null }) {
  const host = useRef<HTMLDivElement>(null);
  const view = useRef<EditorView | null>(null);
  const live = useRef<Live>({ onChange: props.onChange, onBlur: props.onBlur, completions: props.completions ?? [], props });
  live.current = { onChange: props.onChange, onBlur: props.onBlur, completions: props.completions ?? [], props };
  const compartments = useRef({ language: new Compartment(), editable: new Compartment(), attrs: new Compartment(), size: new Compartment() });
  const { language, readOnly = false, disabled = false, rows = 8 } = props;
  const locked = readOnly || disabled;

  const contentAttributes = (p: CodeEditorProps): Record<string, string> => {
    const attrs: Record<string, string> = { spellcheck: 'false', autocapitalize: 'off', 'data-language': p.language };
    if (p.id) attrs.id = p.id;
    if (p['aria-label']) attrs['aria-label'] = p['aria-label'];
    if (p['aria-labelledby']) attrs['aria-labelledby'] = p['aria-labelledby'];
    if (p['aria-describedby']) attrs['aria-describedby'] = p['aria-describedby'];
    if (p['aria-invalid'] !== undefined && p['aria-invalid'] !== false && p['aria-invalid'] !== 'false') attrs['aria-invalid'] = 'true';
    if (p['aria-required'] !== undefined && p['aria-required'] !== false && p['aria-required'] !== 'false') attrs['aria-required'] = 'true';
    if (p.readOnly || p.disabled) attrs['aria-readonly'] = 'true';
    if (p.disabled) attrs['aria-disabled'] = 'true';
    return attrs;
  };

  const sizeTheme = (lines: number) =>
    EditorView.theme({
      '.cm-content, .cm-gutter': { minHeight: `${Math.max(1, lines) * LINE_HEIGHT_EM}em` },
      '&': { maxHeight: `max(60vh, ${Math.max(1, lines) * LINE_HEIGHT_EM + 1}em)` },
    });

  // Se crea una vez; lo que cambia después se reconfigura por compartimentos o se lee de `live`.
  useLayoutEffect(() => {
    const parent = host.current;
    if (!parent) return;
    const c = compartments.current;
    const p = live.current.props;
    const extensions: Extension[] = [
      lineNumbers(),
      highlightActiveLineGutter(),
      highlightSpecialChars(),
      history(),
      foldGutter(),
      drawSelection(),
      indentOnInput(),
      syntaxHighlighting(highlightStyle),
      bracketMatching(),
      closeBrackets(),
      autocompletion({ activateOnTyping: true, icons: true }),
      EditorState.languageData.of(() => sourcesOf(live.current).map((s) => ({ autocomplete: adapt(s) }))),
      highlightActiveLine(),
      highlightSelectionMatches(),
      lintGutter(),
      linter(
        (v): Diagnostic[] => {
          const current = live.current.props;
          const text = v.state.doc.toString();
          const local = localDiagnostics(current.language, v.state, current.jsonSchema);
          const external = (current.diagnostics ?? []).map((d) => toRange(text, d));
          return [...local, ...external].map((d) => ({ from: Math.min(d.from, text.length), to: Math.min(d.to, text.length), severity: d.severity, message: d.message }));
        },
        { delay: 300 },
      ),
      keymap.of([
        // Con la lista de propuestas abierta, Escape solo la cierra (no cierra el diálogo que contiene el editor).
        { key: 'Escape', run: (v) => completionStatus(v.state) !== null && closeCompletion(v) },
        ...closeBracketsKeymap,
        ...defaultKeymap,
        ...searchKeymap,
        ...historyKeymap,
        ...foldKeymap,
        ...completionKeymap,
        ...lintKeymap,
        indentWithTab,
      ]),
      editorTheme,
      EditorView.updateListener.of((update) => {
        if (update.docChanged) live.current.onChange?.(update.state.doc.toString());
        if (update.focusChanged && !update.view.hasFocus) live.current.onBlur?.();
      }),
      c.language.of(languageExtension(p.language)),
      c.editable.of(lockExtensions(Boolean(p.readOnly || p.disabled))),
      c.attrs.of(EditorView.contentAttributes.of(contentAttributes(p))),
      c.size.of(sizeTheme(p.rows ?? 8)),
      p.placeholder ? placeholderText(p.placeholder) : [],
    ];
    const created = new EditorView({ parent, state: EditorState.create({ doc: p.value, extensions }) });
    view.current = created;
    editorHandles.set(parent, {
      reveal: (line, options) => {
        const doc = created.state.doc;
        const target = Math.min(Math.max(line, 1), doc.lines);
        const anchor = offsetOf(doc.toString(), target, options.column ?? 1);
        const head = options.selectToEnd ? doc.line(target).to : anchor;
        created.dispatch({ selection: { anchor, head }, effects: EditorView.scrollIntoView(anchor, { y: 'center' }) });
        if (options.focus !== false) created.focus();
      },
    });
    if (props.autoFocus) {
      const max = created.state.doc.length;
      created.dispatch({ selection: { anchor: Math.min(props.autoFocus.anchor, max), head: Math.min(props.autoFocus.head, max) } });
      created.focus();
    }
    return () => {
      editorHandles.delete(parent);
      created.destroy();
      view.current = null;
    };
    // Solo al montar: los cambios de props se aplican en los efectos de abajo.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // Texto que cambia desde fuera (deshacer del documento, otro step seleccionado, plantilla insertada).
  useEffect(() => {
    const v = view.current;
    if (!v) return;
    const current = v.state.doc.toString();
    if (current === props.value) return;
    const head = Math.min(v.state.selection.main.head, props.value.length);
    v.dispatch({ changes: { from: 0, to: current.length, insert: props.value }, selection: { anchor: head } });
  }, [props.value]);

  useEffect(() => {
    view.current?.dispatch({ effects: compartments.current.language.reconfigure(languageExtension(language)) });
  }, [language]);
  useEffect(() => {
    view.current?.dispatch({ effects: compartments.current.editable.reconfigure(lockExtensions(locked)) });
  }, [locked]);
  useEffect(() => {
    view.current?.dispatch({ effects: compartments.current.size.reconfigure(sizeTheme(rows)) });
  }, [rows]);
  const attrs = contentAttributes(props);
  const attrsKey = JSON.stringify(attrs);
  useEffect(() => {
    view.current?.dispatch({ effects: compartments.current.attrs.reconfigure(EditorView.contentAttributes.of(attrs)) });
    // `attrsKey` resume `attrs`.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [attrsKey]);
  // Diagnósticos de fuera o schema nuevos: se vuelve a comprobar ya, sin esperar a una edición.
  useEffect(() => {
    if (view.current) forceLinting(view.current);
  }, [props.diagnostics, props.jsonSchema]);

  // Etiqueta de `Field` (<label for=id>): una etiqueta no nombra un div editable, así que se enlaza por aria-labelledby y su clic da el foco.
  useEffect(() => {
    const id = props.id;
    if (!id || props['aria-label'] || props['aria-labelledby'] || !view.current) return;
    const label = document.querySelector<HTMLLabelElement>(`label[for="${CSS.escape(id)}"]`);
    if (!label) return;
    if (!label.id) label.id = `${id}-label`;
    const content = view.current.contentDOM;
    content.setAttribute('aria-labelledby', label.id);
    const focus = (e: MouseEvent) => {
      e.preventDefault();
      view.current?.focus();
    };
    label.addEventListener('click', focus);
    return () => label.removeEventListener('click', focus);
  }, [props.id, props['aria-label'], props['aria-labelledby'], attrsKey]); // eslint-disable-line react-hooks/exhaustive-deps

  return <div ref={host} className={['code-editor__cm', disabled ? 'code-editor__cm--disabled' : ''].filter(Boolean).join(' ')} />;
}

function lockExtensions(locked: boolean): Extension {
  return locked ? [EditorState.readOnly.of(true), EditorView.editable.of(true), readOnlyTheme] : [];
}

