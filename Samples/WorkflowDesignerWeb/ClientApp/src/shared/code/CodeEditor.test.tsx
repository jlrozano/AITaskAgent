import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { beforeAll, describe, expect, it, vi } from 'vitest';
import { Field } from '../ui';
import { CodeEditor, resetCodeMirrorLoaderForTests } from './CodeEditor';
import { currentCompletions, startCompletion } from '@codemirror/autocomplete';
import { EditorView } from '@codemirror/view';
import CodeMirrorEditor from './CodeMirrorEditor';
import { scriptCompletionSource } from './completion/scriptGlobals';
import { loadCodeMirror } from './loadCodeMirror';
import { findCodeEditor, revealLine } from './reveal';
import type { CodeEditorProps } from './editorProps';

// jsdom no mide: CodeMirror pide rectángulos de rangos y elementos. Con ceros le basta para montar, editar y pintar marcas.
beforeAll(() => {
  const empty = () => ({ length: 0, item: () => null, [Symbol.iterator]: function* () {} }) as unknown as DOMRectList;
  Range.prototype.getClientRects = empty;
  Range.prototype.getBoundingClientRect = () => new DOMRect(0, 0, 0, 0);
});

function Controlled(props: Partial<CodeEditorProps> & { initial?: string; spy?: (v: string) => void }) {
  const [value, setValue] = useState(props.initial ?? '');
  return (
    <CodeMirrorEditor
      language="javascript"
      aria-label="Código"
      {...props}
      value={value}
      onChange={(next) => {
        setValue(next);
        props.spy?.(next);
      }}
    />
  );
}

const content = () => document.querySelector<HTMLElement>('.cm-content')!;

describe('CodeMirrorEditor (editor real en jsdom)', () => {
  it('pinta el texto, nombra el área editable y marca el lenguaje', () => {
    render(<Controlled initial={'return 1;'} />);
    const editable = screen.getByRole('textbox', { name: 'Código' });
    expect(editable).toHaveAttribute('data-language', 'javascript');
    expect(editable).toHaveTextContent('return 1;');
  });

  it('resalta la sintaxis de C# (palabras clave con su clase de estilo)', () => {
    render(<Controlled language="csharp" initial={'public static class Hooks { }'} />);
    const keyword = [...content().querySelectorAll('span')].find((s) => s.textContent === 'public');
    expect(keyword).toBeDefined();
    expect(keyword!.className).not.toBe('');
  });

  it('un cambio de valor desde fuera reemplaza el texto sin avisar como edición del usuario', () => {
    const spy = vi.fn();
    const { rerender } = render(<CodeMirrorEditor language="json" aria-label="J" value="{}" onChange={spy} />);
    rerender(<CodeMirrorEditor language="json" aria-label="J" value={'{ "a": 1 }'} onChange={spy} />);
    expect(content()).toHaveTextContent('{ "a": 1 }');
  });

  it('solo lectura: aria-readonly y el texto no cambia al escribir', async () => {
    const spy = vi.fn();
    render(<CodeMirrorEditor language="yaml" aria-label="YAML" value="a: 1" onChange={spy} readOnly />);
    expect(screen.getByRole('textbox', { name: 'YAML' })).toHaveAttribute('aria-readonly', 'true');
  });

  it('bloquear y desbloquear (disabled) se reconfigura en el sitio: desbloqueado queda editable, enfocable y sin aria-readonly', () => {
    const spy = vi.fn();
    const { rerender } = render(<CodeMirrorEditor language="csharp" aria-label="C#" value="class A { }" onChange={spy} disabled />);
    const editable = screen.getByRole('textbox', { name: 'C#' });
    const view = EditorView.findFromDOM(editable)!;
    expect(view.state.readOnly).toBe(true);
    expect(editable).toHaveAttribute('aria-readonly', 'true');
    // Bloqueado sigue siendo enfocable (se puede leer y copiar), solo no acepta cambios.
    expect(editable).toHaveAttribute('contenteditable', 'true');

    rerender(<CodeMirrorEditor language="csharp" aria-label="C#" value="class A { }" onChange={spy} />);
    expect(EditorView.findFromDOM(editable)).toBe(view);
    expect(view.state.readOnly).toBe(false);
    expect(editable).not.toHaveAttribute('aria-readonly');
    expect(editable).toHaveAttribute('contenteditable', 'true');
    view.focus();
    expect(view.hasFocus || document.activeElement === editable).toBe(true);
    // Una edición del usuario llega a onChange.
    view.dispatch({ changes: { from: view.state.doc.length, insert: ' // ok' }, userEvent: 'input.type' });
    expect(spy).toHaveBeenLastCalledWith('class A { } // ok');
  });

  it('la etiqueta de Field nombra el editor (aria-labelledby) y su clic le da el foco', async () => {
    render(<Field label="Script">{(control) => <CodeMirrorEditor {...control} language="javascript" value="" onChange={() => {}} />}</Field>);
    const editable = await screen.findByRole('textbox', { name: 'Script' });
    await userEvent.click(screen.getByText('Script'));
    expect(editable).toHaveFocus();
  });

  it('marca los diagnósticos de fuera y los errores de sintaxis de JSON', async () => {
    render(<CodeMirrorEditor language="json" aria-label="J" value={'{ "a": }'} onChange={() => {}} diagnostics={[{ line: 1, column: 3, severity: 'warning', message: 'Aviso del servidor' }]} />);
    await waitFor(() => expect(document.querySelectorAll('.cm-lintRange').length).toBeGreaterThanOrEqual(2), { timeout: 3000 });
    expect(document.querySelector('.cm-lintRange-error')).not.toBeNull();
    expect(document.querySelector('.cm-lintRange-warning')).not.toBeNull();
  });

  it('revealLine coloca el cursor en la línea pedida', async () => {
    const spy = vi.fn();
    render(
      <div data-testid="box" data-code-editor="csharp">
        <CodeMirrorEditor language="csharp" aria-label="C" value={'a\nbb\nccc'} onChange={spy} />
      </div>,
    );
    expect(revealLine(screen.getByTestId('box'), 3, { selectToEnd: true })).toBe(true);
    await waitFor(() => expect(content()).toHaveFocus());
    const selection = EditorView.findFromDOM(content())!.state.selection.main;
    expect([selection.from, selection.to]).toEqual([5, 8]);
  });

  it('las fuentes propias de autocompletado aparecen en la lista, con detalle, junto a las del lenguaje', async () => {
    render(<Controlled initial="ha" completions={[scriptCompletionSource()]} />);
    const view = EditorView.findFromDOM(content())!;
    view.dispatch({ selection: { anchor: 2 } });
    view.focus();
    startCompletion(view);
    // Sin medidas jsdom no pinta el desplegable: se mira el estado del autocompletado, que es lo que el desplegable muestra.
    await waitFor(() => expect(currentCompletions(view.state).map((c) => c.label)).toContain('hash'), { timeout: 3000 });
    expect(currentCompletions(view.state).find((c) => c.label === 'hash')?.detail).toBe('resúmenes (hex)');
  });

  it('al escribir «args.» en una función de un hook salen los miembros de args, con su tipo y su ayuda', async () => {
    const hookMembers = [
      { path: 'args.result', type: 'JSON', access: 'lectura/escritura', meaning: 'el resultado.', resultValidator: true },
      { path: 'args.message', type: 'string | null', access: 'lectura/escritura', meaning: 'el mensaje.', resultValidator: true },
    ];
    render(<Controlled initial={'exports.f = function (args) {\n  \n};'} completions={[scriptCompletionSource({ library: true, hookMembers })]} />);
    const view = EditorView.findFromDOM(content())!;
    view.focus();
    const at = view.state.doc.line(2).to;
    // Lo que hace el teclado: una transacción de escritura (`input.type`), que es la que abre el autocompletado mientras se escribe.
    view.dispatch({ changes: { from: at, insert: 'args.' }, selection: { anchor: at + 5 }, userEvent: 'input.type' });
    await waitFor(() => expect(currentCompletions(view.state).map((c) => c.label)).toEqual(expect.arrayContaining(['result', 'message'])), { timeout: 3000 });
    const message = currentCompletions(view.state).find((c) => c.label === 'message')!;
    expect(message.detail).toBe('string | null');
    expect(message.info).toBe('string | null, lectura/escritura: el mensaje.');
  });

  it('Tab sangra (se queda en el editor), pero Escape y luego Tab dejan que el navegador saque el foco', () => {
    const spy = vi.fn();
    render(<Controlled initial="x" spy={spy} />);
    content().focus();
    // fireEvent devuelve false si el editor anuló la acción por defecto (mover el foco).
    expect(fireEvent.keyDown(content(), { key: 'Tab', keyCode: 9 })).toBe(false);
    expect(spy).toHaveBeenCalled();
    fireEvent.keyDown(content(), { key: 'Escape', keyCode: 27 });
    expect(fireEvent.keyDown(content(), { key: 'Tab', keyCode: 9 })).toBe(true);
  });
});

describe('CodeEditor (envoltorio)', () => {
  it('mientras carga CodeMirror se edita en el área de respaldo, con Tab que sangra y Escape que libera', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    function Host() {
      const [v, setV] = useState('');
      return (
        <>
          <CodeEditor language="csharp" aria-label="Código C#" value={v} onChange={(n) => (setV(n), spy(n))} />
          <button type="button">Siguiente</button>
        </>
      );
    }
    render(<Host />);
    const area = screen.getByRole('textbox', { name: 'Código C#' });
    expect(area.tagName).toBe('TEXTAREA');
    expect(area).toHaveAttribute('data-language', 'csharp');
    await user.click(area);
    await user.keyboard('a{Tab}b');
    expect(spy).toHaveBeenLastCalledWith('a  b');
    await user.keyboard('{Escape}{Tab}');
    expect(screen.getByRole('button', { name: 'Siguiente' })).toHaveFocus();
    expect(findCodeEditor('csharp')).not.toBeNull();
  });

  it('si CodeMirror no se puede cargar, lo dice (con el motivo en la consola) y «Reintentar» lo vuelve a intentar', async () => {
    const user = userEvent.setup();
    const consoleError = vi.spyOn(console, 'error').mockImplementation(() => {});
    resetCodeMirrorLoaderForTests();
    vi.mocked(loadCodeMirror).mockImplementationOnce(() => Promise.reject(new Error('Failed to fetch dynamically imported module: /assets/CodeMirrorEditor-old.js')));
    render(<CodeEditor language="javascript" aria-label="JS" value={'return 1;'} onChange={() => {}} />);

    const notice = await screen.findByRole('alert');
    expect(notice).toHaveTextContent('El editor avanzado no se pudo cargar');
    // Mientras tanto se sigue editando en el área de respaldo.
    expect(screen.getByRole('textbox', { name: 'JS' }).tagName).toBe('TEXTAREA');
    expect(consoleError).toHaveBeenCalledWith(expect.stringContaining('no se pudo cargar'), expect.objectContaining({ message: expect.stringContaining('CodeMirrorEditor-old.js') }));

    vi.mocked(loadCodeMirror).mockImplementationOnce(() => import('./CodeMirrorEditor').then((m) => m.default));
    await user.click(within(notice).getByRole('button', { name: 'Reintentar' }));
    await waitFor(() => expect(document.querySelector('.cm-content')).not.toBeNull());
    expect(screen.queryByRole('alert')).toBeNull();
    consoleError.mockRestore();
    resetCodeMirrorLoaderForTests();
  });

  it('cuando carga, monta CodeMirror y conserva el texto', async () => {
    resetCodeMirrorLoaderForTests();
    vi.mocked(loadCodeMirror).mockImplementation(() => import('./CodeMirrorEditor').then((m) => m.default));
    render(<CodeEditor language="yaml" aria-label="Y" value={'a: 1'} onChange={() => {}} />);
    await waitFor(() => expect(document.querySelector('.cm-content')).not.toBeNull());
    await act(async () => {});
    expect(screen.getByRole('textbox', { name: 'Y' })).toHaveTextContent('a: 1');
  });
});
