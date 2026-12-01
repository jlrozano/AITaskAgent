// Un step C# en el inspector (§15): el código es un editor de C#, «Compilar» sitúa cada error del compilador en su línea dentro del código
// y el editor del C# compartido del paquete (`csharp/shared.cs`) guarda, enseña sus errores y alimenta el selector de hooks.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, useRef } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../../api/mock';
import { mockPackageId } from '../../api/mockPackages';
import type { StepNodeDto, WorkflowDocumentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { findStep } from '../../domain';
import { acceptEditor, openEditor } from '../../test/gridDialog';
import { useCatalog, useEnvironment, useHooks, usePackages, useWorkflow } from '../../state';
import { Inspector } from './Inspector';

const FIRST = 'classify-and-route';

function Boot({ doc, select }: { doc: WorkflowDocumentDto; select: string | null }) {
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
    if (select) actions.select(select);
  }, [ready, actions, current, doc, select]);
  return null;
}

function HookNames() {
  const { hooks } = useHooks();
  return <span data-testid="hook-names">{hooks.map((h) => `${h.name}|${h.kind}|${h.source}`).join(',')}</span>;
}

function Probe({ onDoc }: { onDoc: (d: WorkflowDocumentDto) => void }) {
  const { document } = useWorkflow();
  onDoc(document);
  return null;
}

function mountStep(step: StepNodeDto) {
  const doc: WorkflowDocumentDto = { name: 'cs-doc', steps: [step] };
  const state = { current: doc };
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  render(
    <AppProviders api={api}>
      <Boot doc={doc} select={step.id} />
      <Probe onDoc={(d) => (state.current = d)} />
      <Inspector />
    </AppProviders>,
  );
  return { api, step: () => findStep(state.current, step.id) as StepNodeDto };
}

describe('Inspector: step CSharpStep', () => {
  it('el código se edita en un editor de C# (monoespaciado, Tab sangra) y se guarda en la propiedad code', async () => {
    const user = userEvent.setup();
    const view = mountStep({ id: 'norm', type: 'CSharpStep', properties: { code: 'return call.Ok(1);' } });

    await screen.findByLabelText('code *');
    const code = within(await openEditor(user, 'code')).getByRole('textbox');
    expect(code).toHaveAttribute('data-language', 'csharp');
    expect(code).toHaveClass('inspector-mono');
    await user.click(code);
    await user.keyboard('{Control>}{End}{/Control}{Tab}// fin');
    expect(view.step().properties.code).toBe('return call.Ok(1);');
    await acceptEditor(user);
    expect(view.step().properties.code).toBe('return call.Ok(1);  // fin');
  });

  it('«Compilar» sitúa el error en su línea dentro del código y el botón la selecciona en el editor', async () => {
    const user = userEvent.setup();
    mountStep({ id: 'norm', type: 'CSharpStep', properties: { code: 'var a = 1;\nreturn call.Ok(nope);' } });
    await screen.findByLabelText('code *');

    await user.click(await screen.findByRole('button', { name: 'Compilar' }));

    const list = await screen.findByRole('list', { name: 'Errores del compilador' });
    expect(within(list).getByText('return call.Ok(nope);')).toBeInTheDocument();
    expect(list).toHaveTextContent('CS0103');
    // La línea del YAML queda para el mensaje; aquí se cita la del código, con su columna.
    await user.click(within(list).getByRole('button', { name: 'Línea 2, columna 16' }));
    // El editor del código es un diálogo: el botón de la línea lo abre y selecciona la línea.
    const code = within(await screen.findByRole('dialog')).getByRole('textbox') as HTMLTextAreaElement;
    await waitFor(() => expect(code.selectionStart).toBe('var a = 1;\n'.length + 15));
    expect(code.selectionEnd).toBe('var a = 1;\nreturn call.Ok(nope);'.length);
  });

  it('sin errores de compilación lo dice, y editar el código borra el resultado anterior', async () => {
    const user = userEvent.setup();
    mountStep({ id: 'norm', type: 'CSharpStep', properties: { code: 'return call.Ok(1);' } });
    await screen.findByLabelText('code *');

    await user.click(await screen.findByRole('button', { name: 'Compilar' }));
    expect(await screen.findByText('Sin errores de compilación.')).toBeInTheDocument();

    const code = within(await openEditor(user, 'code')).getByRole('textbox');
    await user.type(code, ' ');
    await acceptEditor(user);
    expect(screen.queryByText('Sin errores de compilación.')).not.toBeInTheDocument();
  });

  it('un step que no es C# no ofrece «Compilar»', async () => {
    mountStep({ id: 'calc', type: 'ScriptStep', properties: { script: 'return 1;' } });
    await screen.findByLabelText('script *');
    expect(screen.queryByRole('button', { name: 'Compilar' })).not.toBeInTheDocument();
  });
});

describe('Inspector: C# del paquete (csharp/shared.cs)', () => {
  const shared = 'public static class Checks\n{\n    [Validator]\n    public static Task<(bool IsValid, string? Error)> NotEmpty(ValidateArgs args) => null!;\n}\n';

  function mountShared() {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    render(
      <AppProviders api={api}>
        <Boot doc={{ name: 'cs-doc', steps: [] }} select={null} />
        <HookNames />
        <Inspector />
      </AppProviders>,
    );
    return api;
  }

  it('carga el fichero del paquete, guarda al pulsar «Guardar C#» y los hooks que declara salen en el selector', async () => {
    const user = userEvent.setup();
    const api = mountShared();
    const area = (await screen.findByLabelText('C# compartido (csharp/shared.cs)')) as HTMLTextAreaElement;
    await waitFor(() => expect(area).toBeEnabled());
    expect(area).toHaveValue('');
    const save = screen.getByRole('button', { name: 'Guardar C#' });
    expect(save).toBeDisabled();
    expect(screen.getByTestId('hook-names')).not.toHaveTextContent('Checks.NotEmpty');

    await user.click(area);
    await user.paste(shared);
    expect(screen.getByText(/Cambios sin guardar/)).toBeInTheDocument();
    await user.click(save);

    await waitFor(() => expect(screen.getByTestId('hook-names')).toHaveTextContent('Checks.NotEmpty|stepValidator|unit:' + FIRST));
    expect(screen.queryByText(/Cambios sin guardar/)).not.toBeInTheDocument();
    expect(await api.getSharedCSharp(mockPackageId(FIRST))).toEqual({ text: shared });
    expect(screen.getByRole('button', { name: 'Guardar C#' })).toBeDisabled();
  });

  it('un texto vacío borra el fichero del paquete y sus hooks', async () => {
    const user = userEvent.setup();
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    render(
      <AppProviders api={api}>
        <Boot doc={{ name: 'cs-doc', steps: [] }} select={null} />
        <HookNames />
        <Inspector />
      </AppProviders>,
    );
    const area = (await screen.findByLabelText('C# compartido (csharp/shared.cs)')) as HTMLTextAreaElement;
    await waitFor(() => expect(area).toBeEnabled());
    await user.click(area);
    await user.paste(shared);
    await user.click(screen.getByRole('button', { name: 'Guardar C#' }));
    await waitFor(() => expect(screen.getByTestId('hook-names')).toHaveTextContent('Checks.NotEmpty'));

    await user.clear(area);
    await user.click(screen.getByRole('button', { name: 'Guardar C#' }));

    await waitFor(() => expect(screen.getByTestId('hook-names')).not.toHaveTextContent('Checks.NotEmpty'));
    expect(await api.getSharedCSharp(mockPackageId(FIRST))).toEqual({ text: null });
  });
});
