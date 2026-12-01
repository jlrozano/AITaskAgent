// «Lenguaje» de un step de código (JavaScript ↔ C#): cambia el tipo del step en un paso de deshacer, conserva el código comentado y el
// editor pasa al lenguaje nuevo.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, useRef } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../../api/mock';
import type { StepNodeDto, WorkflowDocumentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { findStep } from '../../domain';
import { openEditor } from '../../test/gridDialog';
import { useCatalog, useEnvironment, usePackages, useWorkflow } from '../../state';
import { Inspector } from './Inspector';

const FIRST = 'classify-and-route';

function Boot({ doc }: { doc: WorkflowDocumentDto }) {
  const { actions } = useWorkflow();
  const { open, current } = usePackages();
  const catalog = useCatalog();
  const env = useEnvironment();
  const started = useRef(false);
  useEffect(() => {
    void open(FIRST);
  }, [open]);
  const ready = !catalog.loading && current !== null && env.environment !== null;
  useEffect(() => {
    if (!ready || started.current) return;
    started.current = true;
    actions.load(doc, null, { fileName: current!.name });
    actions.select(doc.steps[0]!.id);
  }, [ready, actions, current, doc]);
  return null;
}

function Probe({ onDoc, onUndo }: { onDoc: (d: WorkflowDocumentDto) => void; onUndo: (undo: () => void) => void }) {
  const { document, actions } = useWorkflow();
  onDoc(document);
  onUndo(actions.undo);
  return null;
}

function mount(step: StepNodeDto) {
  const doc: WorkflowDocumentDto = { name: 'lang', steps: [step] };
  const state = { doc, undo: () => {} };
  render(
    <AppProviders api={createMockApi({ latencyMs: 0, eventDelayMs: 0 })}>
      <Boot doc={doc} />
      <Probe onDoc={(d) => (state.doc = d)} onUndo={(u) => (state.undo = u)} />
      <Inspector />
    </AppProviders>,
  );
  return { step: () => findStep(state.doc, step.id) as StepNodeDto, undo: () => state.undo() };
}

describe('Inspector: lenguaje del código', () => {
  it('un ScriptStep pasa a C# con un clic: tipo, código comentado y editor de C#; Ctrl+Z (deshacer) lo devuelve', async () => {
    const user = userEvent.setup();
    const { step, undo } = mount({ id: 'calc', type: 'ScriptStep', properties: { script: 'return 1;', uses: ['util'] } });
    const group = await screen.findByRole('radiogroup', { name: 'Lenguaje' });
    expect(screen.getByRole('radio', { name: 'JavaScript' })).toHaveAttribute('aria-checked', 'true');
    expect(group).toBeInTheDocument();
    await user.click(screen.getByRole('radio', { name: 'C#' }));
    await waitFor(() => expect(step().type).toBe('CSharpStep'));
    expect(step().properties.script).toBeUndefined();
    expect(step().properties.uses).toBeUndefined();
    expect(String(step().properties.code)).toMatch(/^return call\.Ok\(call\.Input\.Value\);[\s\S]*\/\/ return 1;/);
    expect(within(screen.getByRole('region', { name: 'Lenguaje del código' })).getByRole('status')).toHaveTextContent('uses');
    expect(screen.getByRole('radio', { name: 'C#' })).toHaveAttribute('aria-checked', 'true');
    const dialog = await openEditor(user, 'code');
    expect(dialog.querySelector('[data-code-editor="csharp"] textarea')).toHaveAttribute('data-language', 'csharp');
    await user.click(within(dialog).getByRole('button', { name: 'Cancelar' }));
    undo();
    await waitFor(() => expect(step().type).toBe('ScriptStep'));
    expect(step().properties.script).toBe('return 1;');
  });

  it('las flechas cambian de lenguaje como en un grupo de radios', async () => {
    const user = userEvent.setup();
    const { step } = mount({ id: 'calc', type: 'CSharpStep', properties: { code: 'return call.Ok();' } });
    const csharp = await screen.findByRole('radio', { name: 'C#' });
    csharp.focus();
    await user.keyboard('{ArrowLeft}');
    await waitFor(() => expect(step().type).toBe('ScriptStep'));
    expect(screen.getByRole('radio', { name: 'JavaScript' })).toHaveFocus();
  });

  it('un step que no es de código no tiene selector de lenguaje', async () => {
    mount({ id: 'w', type: 'LlmStep', properties: {} });
    await screen.findByRole('tab', { name: 'Propiedades' });
    expect(screen.queryByRole('radiogroup', { name: 'Lenguaje' })).toBeNull();
  });
});
