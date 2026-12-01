// La IExtension del plugin en la interfaz: el punto de entrada, lo que declara Info() frente a lo que Register registró y el diálogo de confianza
// (que enseña la clase leída por metadatos y avisa de que su código solo corre después de aprobar).
import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { createMockApi } from '../../api/mock';
import type { ExtensionEntryDto, PluginDto, TrustRequestDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { PluginCard } from './PluginCard';
import { PluginTrustDialog } from './PluginTrustDialog';
import { describeProblemCode } from './pluginModel';
import { PluginsView } from './PluginsView';

const entry = (kind: string, name: string, type?: string): ExtensionEntryDto => ({ kind, name, type: type ?? null });

const dto = (extra: Partial<PluginDto> = {}): PluginDto => ({
  id: 'Acme',
  version: '1.0.0',
  origin: 'folder',
  state: 'loaded',
  steps: [],
  tools: [],
  hooks: [],
  responseTypes: [],
  hasTemplates: false,
  rootSections: [],
  warnings: [],
  notes: [],
  ...extra,
});

function mountCard(plugin: PluginDto) {
  render(
    <AppProviders api={createMockApi({ latencyMs: 0, eventDelayMs: 0 })}>
      <ul>
        <PluginCard plugin={plugin} pending={undefined} busy={false} onReview={vi.fn()} onRemove={vi.fn()} />
      </ul>
    </AppProviders>,
  );
}

describe('PluginCard: la IExtension', () => {
  it('muestra el punto de entrada y, cargado, que Info() coincide con lo que Register registró', async () => {
    mountCard(
      dto({
        extension: {
          type: 'Acme.AcmeExtension',
          declared: [entry('step', 'AcmeStep', 'Acme.Step'), entry('tool', 'acme_tool')],
          registered: [entry('step', 'AcmeStep', 'Acme.Step'), entry('tool', 'acme_tool')],
          missing: [],
          extra: [],
        },
      }),
    );

    const card = await screen.findByRole('listitem', { name: 'Plugin Acme' });
    expect(within(card).getByText('Punto de entrada')).toBeInTheDocument();
    expect(card).toHaveTextContent('Acme.AcmeExtension');
    await userEvent.click(within(card).getByText('Info() y registro'));
    expect(within(card).getByTestId('info-summary')).toHaveTextContent('Info() declara 2 elemento(s) y Register registró lo mismo.');
    expect(within(card).getByRole('list', { name: 'Registrado por Acme' })).toHaveTextContent('Paso: AcmeStep');
    expect(within(card).queryByRole('list', { name: /Declarado y no registrado/ })).not.toBeInTheDocument();
  });

  it('marca lo declarado y no registrado y lo registrado y no declarado cuando Info() no coincide', async () => {
    mountCard(
      dto({
        extension: {
          type: 'Acme.AcmeExtension',
          declared: [entry('step', 'AcmeStep'), entry('tool', 'ghost_tool')],
          registered: [entry('step', 'AcmeStep'), entry('hook', 'Acme.Shout')],
          missing: [entry('tool', 'ghost_tool')],
          extra: [entry('hook', 'Acme.Shout')],
        },
        warnings: [{ code: 'info-mismatch', message: 'Info() of Acme.AcmeExtension does not match what Register registered.' }],
      }),
    );

    const card = await screen.findByRole('listitem', { name: 'Plugin Acme' });
    await userEvent.click(within(card).getByText('Info() y registro'));
    expect(within(card).getByTestId('info-summary')).toHaveTextContent('Info() no coincide con lo que Register registró: se usa lo registrado de verdad.');
    expect(within(card).getByRole('list', { name: 'Declarado y no registrado por Acme' })).toHaveTextContent('Tool: ghost_tool');
    expect(within(card).getByRole('list', { name: 'Registrado y no declarado por Acme' })).toHaveTextContent('Hook: Acme.Shout');
    await userEvent.click(within(card).getByText(/Avisos y notas/));
    expect(within(card).getByLabelText('Avisos de Acme')).toHaveTextContent(describeProblemCode('info-mismatch'));
  });

  it('un plugin que espera confianza solo enseña la clase: su código no se ha ejecutado', async () => {
    mountCard(dto({ state: 'pending-trust', extension: { type: 'Acme.AcmeExtension', declared: [], registered: [], missing: [], extra: [] } }));

    const card = await screen.findByRole('listitem', { name: 'Plugin Acme' });
    expect(card).toHaveTextContent('Acme.AcmeExtension');
    expect(card).toHaveTextContent('su código solo se ejecuta tras aprobar');
    expect(within(card).queryByText('Info() y registro')).not.toBeInTheDocument();
  });

  it('un plugin sin IExtension no pinta punto de entrada ni la sección de Info()', async () => {
    mountCard(dto());

    const card = await screen.findByRole('listitem', { name: 'Plugin Acme' });
    expect(within(card).queryByText('Punto de entrada')).not.toBeInTheDocument();
    expect(within(card).queryByText('Info() y registro')).not.toBeInTheDocument();
  });
});

describe('Diálogo de confianza: la IExtension', () => {
  const request = (contributions: TrustRequestDto['contributions']): TrustRequestDto => ({
    id: 'Acme',
    version: '1.0.0',
    sha512: 'sha512-x',
    closure: 'sha256-y',
    dependencies: [],
    assemblies: ['Acme.dll'],
    kind: 'install',
    askedAtUtc: '2026-10-22T10:00:00Z',
    origin: 'folder',
    folder: 'C:\\plugins\\Acme',
    contributions,
  });

  const open = (r: TrustRequestDto) =>
    render(<PluginTrustDialog request={r} stale={null} busy={false} error={null} onTrust={vi.fn()} onCancel={vi.fn()} />);

  it('enseña el punto de entrada leído por metadatos y avisa de que Info() y Register solo corren tras aprobar', () => {
    open(request({ assemblies: ['Acme.dll'], steps: [{ tag: 'AcmeStep', type: 'Acme.Step' }], extensions: ['Acme.AcmeExtension'], extension: { type: 'Acme.AcmeExtension' } }));

    const note = screen.getByTestId('trust-extension');
    expect(note).toHaveTextContent('Punto de entrada: IExtension Acme.AcmeExtension');
    expect(note).toHaveTextContent('solo se ejecuta después de que apruebes');
  });

  it('con varias IExtension y sin punto de entrada avisa de que no se podrá cargar', () => {
    open(request({ assemblies: ['Acme.dll'], extensions: ['Acme.One', 'Acme.Two'] }));

    expect(screen.queryByTestId('trust-extension')).not.toBeInTheDocument();
    expect(screen.getByText(/Trae 2 clases/)).toHaveTextContent('Acme.One, Acme.Two');
  });
});

describe('Plugins instalados con la API simulada', () => {
  it('un plugin cargado de la demostración muestra su punto de entrada y que Info() coincide', async () => {
    render(
      <AppProviders api={createMockApi({ latencyMs: 0, eventDelayMs: 0, plugins: { demo: true } })}>
        <PluginsView />
      </AppProviders>,
    );

    const acme = await screen.findByRole('listitem', { name: 'Plugin Acme.Steps' });
    expect(within(acme).getByText('Punto de entrada')).toBeInTheDocument();
    expect(acme).toHaveTextContent('Acme.Steps.AcmeStepsExtension');
    const pending = await screen.findByRole('listitem', { name: 'Plugin ExamplePlugin' });
    expect(pending).toHaveTextContent('su código solo se ejecuta tras aprobar');
  });
});

describe('PluginCard: JavaScript del plugin', () => {
  it('enseña los objetos de script (host.<nombre>: métodos) y las librerías JS', async () => {
    mountCard(
      dto({
        scriptObjects: [{ name: 'inventory', type: 'Acme.InventoryObject', methods: ['stock', 'ping'], description: 'Inventario' }],
        scriptLibraries: ['stock', 'fechas'],
        warnings: [{ code: 'script-library', message: 'js/bad.js: no compila.' }],
      }),
    );

    const card = await screen.findByRole('listitem', { name: 'Plugin Acme' });
    await userEvent.click(within(card).getByText('Objetos de script (1)'));
    const objects = within(card).getByRole('list', { name: 'Objetos de script de Acme' });
    expect(objects).toHaveTextContent('host.inventory: stock, ping Inventario');
    await userEvent.click(within(card).getByText('Librerías JS (2)'));
    expect(within(within(card).getByRole('list', { name: 'Librerías JS de Acme' })).getAllByRole('listitem').map((li) => li.textContent)).toEqual(['stock', 'fechas']);
    expect(card).toHaveTextContent(describeProblemCode('script-library'));
  });

  it('sin ellos (o con un servidor antiguo que no los manda) no hay secciones', async () => {
    mountCard(dto({ scriptObjects: [] }));

    const card = await screen.findByRole('listitem', { name: 'Plugin Acme' });
    expect(within(card).queryByText(/Objetos de script/)).toBeNull();
    expect(within(card).queryByText(/Librerías JS/)).toBeNull();
  });
});
