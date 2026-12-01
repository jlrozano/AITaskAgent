// Un step de un plugin dice bajo la cabecera de qué plugin es (insignia, id, versión) y enlaza a «Plugins instalados»; un step integrado no dice
// nada; uno de un tipo desconocido explica dónde instalar el plugin que lo aporte.
import { render, screen } from '@testing-library/react';
import { useEffect, useRef } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../../api/mock';
import { mockCatalog } from '../../api/mockData';
import type { WorkflowDocumentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { useCatalog, useEnvironment, usePackages, useWorkflow } from '../../state';
import { Inspector } from './Inspector';

const DOC: WorkflowDocumentDto = {
  name: 'plugins',
  steps: [
    { id: 'plug', type: 'AcmeEcho', properties: {} },
    { id: 'core', type: 'GroupStep', properties: {} },
    { id: 'ghost', type: 'NoExiste', properties: {} },
  ],
};

function Boot({ select }: { select: string }) {
  const { open, current } = usePackages();
  const { actions } = useWorkflow();
  const catalog = useCatalog();
  const env = useEnvironment();
  const started = useRef(false);
  useEffect(() => {
    void open('classify-and-route');
  }, [open]);
  const ready = !catalog.loading && current !== null && env.environment !== null;
  useEffect(() => {
    if (!ready || started.current) return;
    started.current = true;
    actions.load(DOC, null, { fileName: current!.name });
    actions.select(select);
  }, [ready, actions, current, select]);
  return null;
}

function setup(select: string) {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  const base = mockCatalog.steps[0]!;
  api.getCatalog = async () => ({
    ...mockCatalog,
    steps: [...mockCatalog.steps, { ...base, tag: 'AcmeEcho', category: 'other', plugin: { id: 'Acme.Steps', version: '1.2.0', origin: 'nuget' } }],
  });
  render(
    <AppProviders api={api}>
      <Boot select={select} />
      <Inspector />
    </AppProviders>,
  );
}

describe('Inspector y plugins', () => {
  it('el step de un plugin lleva la insignia con su id y versión y el enlace a la vista de plugins', async () => {
    setup('plug');
    expect(await screen.findByText('Plugin', { selector: '.inspector-plugin' })).toHaveAttribute('title', 'Acme.Steps');
    expect(screen.getByText(/Acme\.Steps 1\.2\.0/)).toBeInTheDocument();
    expect(screen.getByRole('link', { name: '¿De dónde vienen estos pasos?' })).toHaveAttribute('href', '#/installed');
  });

  it('un step integrado no dice nada (ya no hay nota de «etiqueta tomada del nombre de la clase»)', async () => {
    setup('core');
    expect(await screen.findByRole('heading', { name: 'core' })).toBeInTheDocument();
    expect(screen.queryByText('Plugin', { selector: '.inspector-plugin' })).not.toBeInTheDocument();
    expect(screen.queryByText('Etiqueta tomada del nombre de la clase.')).not.toBeInTheDocument();
  });

  it('un tipo que no está en el catálogo manda a «Plugins instalados»', async () => {
    setup('ghost');
    const note = await screen.findByRole('note');
    expect(note).toHaveTextContent('El tipo «NoExiste» no está en el catálogo');
    expect(note).toHaveTextContent('instálalo en Plugins instalados');
    expect(note).not.toHaveTextContent('extensions');
  });
});
