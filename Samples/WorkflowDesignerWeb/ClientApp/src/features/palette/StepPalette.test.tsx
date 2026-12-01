import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../../api/mock';
import { mockCatalog } from '../../api/mockData';
import { AppProviders } from '../../app/providers';
import { stepsInSlot } from '../../domain';
import { STEP_TAG_MIME } from '../../shared/dnd';
import { useCatalog, useWorkflow, type WorkflowValue } from '../../state';
import { sampleDocument } from '../../test/documents';
import { groupSteps, matchesQuery } from './paletteModel';
import { StepPalette } from './StepPalette';

const probe: { workflow?: WorkflowValue } = {};

function Harness() {
  const workflow = useWorkflow();
  const { loading } = useCatalog();
  probe.workflow = workflow;
  const { actions } = workflow;
  useEffect(() => {
    if (!loading) actions.load(sampleDocument(), null);
  }, [loading, actions]);
  return <StepPalette />;
}

function setup() {
  render(
    <AppProviders api={createMockApi({ latencyMs: 0, eventDelayMs: 0 })}>
      <Harness />
    </AppProviders>,
  );
  return screen.findByRole('list', { name: 'Tipos de step' });
}

describe('groupSteps', () => {
  it('agrupa por categoría en orden fijo y filtra por tag o descripción sin acentos', () => {
    expect(groupSteps(mockCatalog.steps).map((g) => g.category)).toEqual(['flow', 'llm', 'script', 'csharp', 'system']);
    expect(groupSteps(mockCatalog.steps, 'script').flatMap((g) => g.steps.map((s) => s.tag))).toContain('ScriptStep');
    expect(groupSteps(mockCatalog.steps, 'REPITE').flatMap((g) => g.steps.map((s) => s.tag))).toEqual(['LoopStep']);
    expect(groupSteps(mockCatalog.steps, 'ULTIMO').flatMap((g) => g.steps.map((s) => s.tag))).toContain('GroupStep');
    expect(groupSteps(mockCatalog.steps, 'zzz')).toEqual([]);
  });
});

describe('categoría system', () => {
  it('ExecStep va en su propio grupo «Sistema», con el color y la marca de la categoría', async () => {
    expect(groupSteps(mockCatalog.steps).find((g) => g.category === 'system')).toMatchObject({ label: 'Sistema', steps: [{ tag: 'ExecStep' }] });
    expect(groupSteps(mockCatalog.steps, 'ejecutable').flatMap((g) => g.steps.map((s) => s.tag))).toEqual([]);
    expect(groupSteps(mockCatalog.steps, 'batch file').flatMap((g) => g.steps.map((s) => s.tag))).toEqual(['ExecStep']);
    // Una categoría que el frontend no conoce cae en «Otros»: no desaparece.
    const unknown = { ...mockCatalog.steps[0]!, tag: 'Mystery', category: 'nueva' as never };
    expect(groupSteps([unknown]).map((g) => g.category)).toEqual(['other']);

    const list = await setup();
    const group = within(list).getByRole('list', { name: 'Sistema' });
    const item = within(group).getByRole('button', { name: 'ExecStep' });
    expect(item).toHaveAccessibleDescription(/external executable or batch file/);
    expect(item.closest('li')).toHaveClass('palette-cat--system');
  });
});

describe('StepPalette', () => {
  it('muestra los steps por categoría con su descripción y filtra con la búsqueda', async () => {
    const user = userEvent.setup();
    const list = await setup();
    expect(within(list).getByRole('list', { name: 'Flujo' })).toBeInTheDocument();
    expect(within(list).getByRole('button', { name: 'LlmStep' })).toHaveAccessibleDescription(/.+/);
    await user.type(screen.getByLabelText('Buscar steps'), 'parallel');
    expect(within(list).getByRole('button', { name: 'ParallelStep' })).toBeInTheDocument();
    expect(within(list).queryByRole('button', { name: 'LlmStep' })).not.toBeInTheDocument();
  });

  it('con Intro añade al primer nivel o al contenedor seleccionado', async () => {
    const user = userEvent.setup();
    const list = await setup();
    await waitFor(() => expect(probe.workflow?.document.name).toBe('sample'));

    within(list).getByRole('button', { name: 'ScriptStep' }).focus();
    await user.keyboard('{Enter}');
    expect(probe.workflow!.document.steps.at(-1)?.id).toBe('ScriptStep_1');

    act(() => probe.workflow!.actions.select('loop'));
    expect(screen.getByText('loop › steps')).toBeInTheDocument();
    await user.click(within(list).getByRole('button', { name: 'LlmStep' }));
    expect(stepsInSlot(probe.workflow!.document, { stepId: 'loop', container: 'steps' })!.map((s) => s.id)).toEqual(['l1', 'l2', 'LlmStep_1']);
  });

  it('sin selección añade al final de la raíz; con un step raíz seleccionado, justo detrás de él', async () => {
    const user = userEvent.setup();
    const list = await setup();
    await waitFor(() => expect(probe.workflow?.document.name).toBe('sample'));
    expect(screen.getByText('el final del primer nivel')).toBeInTheDocument();
    await user.click(within(list).getByRole('button', { name: 'ScriptStep' }));
    expect(probe.workflow!.document.steps.map((s) => s.id)).toEqual(['a', 'b', 'loop', 'sw', 'ScriptStep_1']);

    act(() => probe.workflow!.actions.select('a'));
    expect(screen.getByText('el primer nivel, tras a')).toBeInTheDocument();
    await user.click(within(list).getByRole('button', { name: 'LlmStep' }));
    expect(probe.workflow!.document.steps.map((s) => s.id)).toEqual(['a', 'LlmStep_1', 'b', 'loop', 'sw', 'ScriptStep_1']);
  });

  it('con un step anidado seleccionado añade como hermano suyo, dentro de su contenedor, y no al final de la raíz', async () => {
    const user = userEvent.setup();
    const list = await setup();
    await waitFor(() => expect(probe.workflow?.document.name).toBe('sample'));
    act(() => probe.workflow!.actions.select('l1'));
    expect(screen.getByText('loop › steps, tras l1')).toBeInTheDocument();
    await user.click(within(list).getByRole('button', { name: 'LlmStep' }));
    expect(stepsInSlot(probe.workflow!.document, { stepId: 'loop', container: 'steps' })!.map((s) => s.id)).toEqual(['l1', 'LlmStep_1', 'l2']);
    expect(probe.workflow!.document.steps.map((s) => s.id)).toEqual(['a', 'b', 'loop', 'sw']);
  });

  it('al arrastrar pone el tag con el tipo del contrato paleta → lienzo', async () => {
    const list = await setup();
    const data = new Map<string, string>();
    const dataTransfer = { setData: (k: string, v: string) => data.set(k, v), effectAllowed: 'none' };
    fireEvent.dragStart(within(list).getByRole('button', { name: 'SwitchStep' }), { dataTransfer });
    expect(data.get(STEP_TAG_MIME)).toBe('SwitchStep');
  });
});

describe('matchesQuery', () => {
  it('exige todos los términos, sin acentos ni mayúsculas (buscador común de steps y plantillas)', () => {
    expect(matchesQuery('ConCuentoActual Antepone el último cuento', 'ULTIMO cuento')).toBe(true);
    expect(matchesQuery('ConCuentoActual', 'cuento zzz')).toBe(false);
    expect(matchesQuery('cualquier cosa', '')).toBe(true);
  });
});
