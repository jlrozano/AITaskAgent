// Editor de código único de la aplicación: resaltado, autocompletado y marcas de problemas (CodeMirror 6, cargado aparte). Mientras se
// carga ese trozo (o si no se pudiera cargar) se edita en un área de texto monoespaciada donde Tab sangra y Escape libera el foco, así
// el editor nunca queda en blanco ni atrapa el teclado. Si la carga falla (un wwwroot antiguo o incompleto, un trozo que el navegador no
// encuentra) no se cae en silencio: un aviso «El editor avanzado no se pudo cargar» con «Reintentar», y el motivo en la consola.
import { useEffect, useLayoutEffect, useRef, useState, type KeyboardEvent, type Ref, type RefObject } from 'react';
import type { CodeEditorProps } from './editorProps';
import { loadCodeMirror, type CodeMirrorComponent } from './loadCodeMirror';
import './codeEditor.css';

export type { CodeEditorProps } from './editorProps';

const INDENT = '  ';

// Una vez cargado, los editores siguientes lo montan directamente.
let loaded: CodeMirrorComponent | null = null;
let loading: Promise<CodeMirrorComponent> | null = null;

/** Solo tests: olvida la carga en curso o hecha (cada test decide cómo carga). */
export function resetCodeMirrorLoaderForTests(): void {
  loaded = null;
  loading = null;
}

export function CodeEditor(props: CodeEditorProps) {
  const [Impl, setImpl] = useState<CodeMirrorComponent | null>(() => loaded);
  const plain = useRef<HTMLTextAreaElement>(null);
  const [handover, setHandover] = useState<{ anchor: number; head: number } | null>(null);
  const [failed, setFailed] = useState(false);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    if (Impl) return;
    let alive = true;
    loading ??= loadCodeMirror();
    loading.then(
      (component) => {
        loaded = component;
        if (!alive) return;
        setFailed(false);
        // Si se estaba escribiendo en el área de respaldo, el foco y el cursor pasan al editor.
        const area = plain.current;
        if (area && document.activeElement === area) setHandover({ anchor: area.selectionStart, head: area.selectionEnd });
        setImpl(() => component);
      },
      (error: unknown) => {
        loading = null; // Se reintentará con «Reintentar» o con el siguiente editor; este se queda con el área de texto.
        console.error('El editor avanzado (CodeMirror) no se pudo cargar; se edita en el área de texto simple.', error);
        if (alive) setFailed(true);
      },
    );
    return () => {
      alive = false;
    };
  }, [Impl, attempt]);

  const classes = ['code-editor', `code-editor--${props.language}`, props.className].filter(Boolean).join(' ');
  return (
    <div className={classes} data-code-editor={props.language}>
      {failed && !Impl && (
        <p className="code-editor__notice" role="alert">
          El editor avanzado no se pudo cargar: se edita sin resaltado ni autocompletado (el motivo está en la consola del navegador).{' '}
          <button type="button" className="code-editor__retry" onClick={() => (setFailed(false), setAttempt((n) => n + 1))}>
            Reintentar
          </button>
        </p>
      )}
      {Impl ? <Impl {...props} autoFocus={handover} /> : <PlainCodeArea ref={plain} {...props} />}
    </div>
  );
}

/** Área de texto de respaldo: Tab sangra; Escape desactiva la sangría hasta el siguiente Tab, que entonces sale del control. */
function PlainCodeArea({
  ref,
  value,
  onChange,
  language,
  readOnly,
  disabled,
  rows = 8,
  id,
  onBlur,
  placeholder,
  ...aria
}: CodeEditorProps & { ref?: Ref<HTMLTextAreaElement> }) {
  const escaped = useRef(false);
  const area = useRef<HTMLTextAreaElement | null>(null);
  const caret = useRef<number | null>(null);
  useLayoutEffect(() => {
    if (caret.current === null) return;
    area.current?.setSelectionRange(caret.current, caret.current);
    caret.current = null;
  });
  const setRefs = (el: HTMLTextAreaElement | null) => {
    area.current = el;
    if (typeof ref === 'function') ref(el);
    else if (ref) (ref as RefObject<HTMLTextAreaElement | null>).current = el;
  };

  const onKeyDown = (e: KeyboardEvent<HTMLTextAreaElement>) => {
    if (e.key === 'Escape') {
      escaped.current = true;
      return;
    }
    if (e.key !== 'Tab' || e.shiftKey || e.ctrlKey || e.metaKey || e.altKey || readOnly) return;
    if (escaped.current) {
      escaped.current = false;
      return;
    }
    e.preventDefault();
    const { selectionStart: start, selectionEnd: end } = e.currentTarget;
    onChange?.(value.slice(0, start) + INDENT + value.slice(end));
    caret.current = start + INDENT.length;
  };

  return (
    <textarea
      ref={setRefs}
      id={id}
      aria-label={aria['aria-label']}
      aria-labelledby={aria['aria-labelledby']}
      aria-describedby={aria['aria-describedby']}
      aria-invalid={aria['aria-invalid']}
      aria-required={aria['aria-required']}
      className="inspector-mono code-editor__plain"
      rows={rows}
      spellCheck={false}
      wrap={language === 'text' ? 'soft' : 'off'}
      data-language={language}
      readOnly={readOnly}
      disabled={disabled}
      placeholder={placeholder}
      value={value}
      onKeyDown={onKeyDown}
      onBlur={onBlur}
      onChange={(e) => onChange?.(e.target.value)}
    />
  );
}
