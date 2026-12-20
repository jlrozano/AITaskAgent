// Campo `tools` (x-editor: 'tools'): aislado y dentro del inspector con las tools del mock.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, useRef, useState } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../../api/mock';
import { mockCatalog, mockFileTools, mockMcpTool } from '../../api/mockData';
import type { JsonValue, StepNodeDto, WorkflowDocumentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { findStep } from '../../domain';
import { TOOLS_TRUST_MESSAGE, useCatalog, useEnvironment, usePackages, useWorkflow } from '../../state';
import { PackagePrompts } from '../packages/PackagePrompts';
import { groupTools } from './fields/ToolsField';
import { acceptEditor, openEditor } from '../../test/gridDialog';
import { Inspector } from './Inspector';
import { PropertyRow } from './PropertyRow';
import { schemaToFields } from './schemaToFields';

const toolsSchema = mockCatalog.steps.find((s) => s.tag === 'LlmStep')!.parameters.properties!.tools!;
const tools = [...mockFileTools, mockMcpTool('docs')];

function Harness({ initial }: { initial?: JsonValue }) {
  const [value, setValue] = useState<JsonValue | undefined>(initial);
  const descriptor = schemaToFields({ type: 'object', properties: { tools: toolsSchema } }, 'LlmStep')[0]!;
  return (
    <>
      <PropertyRow descriptor={descriptor} value={value} onChange={setValue} context={{ profiles: [], prompts: [], tools }} />
      <output data-testid="value">{value === undefined ? '<absent>' : JSON.stringify(value)}</output>
    </>
  );
}
const value = () => screen.getByTestId('value').textContent;

describe('ToolsField', () => {
  it('la pista x-editor tools da un campo tools (no una lista de textos)', () => {
    expect(schemaToFields({ type: 'object', properties: { tools: toolsSchema } }, 'LlmStep')[0]!.kind).toBe('tools');
    expect(schemaToFields({ type: 'object', properties: { x: { type: 'array', items: { type: 'string' } } } })[0]!.kind).toBe('stringList');
  });

  it('agrupa por origen y muestra la descripción de cada tool', () => {
    render(<Harness />);
    expect(groupTools(tools).map((g) => g.source)).toEqual(['FileTools', 'Mcp:docs']);
    const fileTools = screen.getByRole('group', { name: 'FileTools' });
    expect(within(fileTools).getByRole('checkbox', { name: 'read_file' })).toBeInTheDocument();
    expect(within(fileTools).getByText(/Lee un fichero de texto/)).toBeInTheDocument();
    expect(within(screen.getByRole('group', { name: 'Mcp:docs' })).getByRole('checkbox', { name: 'docs_search' })).toBeInTheDocument();
  });

  it('marca y desmarca; sin ninguna quita la propiedad; conserva el orden de la selección', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    await user.click(screen.getByRole('checkbox', { name: 'list_directory' }));
    await user.click(screen.getByRole('checkbox', { name: 'read_file' }));
    expect(value()).toBe('["list_directory","read_file"]');
    await user.click(screen.getByRole('checkbox', { name: 'list_directory' }));
    await user.click(screen.getByRole('checkbox', { name: 'read_file' }));
    expect(value()).toBe('<absent>');
  });

  it('un nombre que el entorno no ofrece se muestra «no disponible», se conserva y se puede quitar', async () => {
    const user = userEvent.setup();
    render(<Harness initial={['read_file', 'ya_no_existe']} />);
    const missing = screen.getByRole('checkbox', { name: 'ya_no_existe (no disponible)' });
    expect(missing).toBeChecked();
    expect(screen.getByRole('checkbox', { name: 'read_file' })).toBeChecked();
    await user.click(screen.getByRole('checkbox', { name: 'search_files' }));
    expect(value()).toBe('["read_file","ya_no_existe","search_files"]');
    await user.click(missing);
    expect(value()).toBe('["read_file","search_files"]');
    expect(screen.queryByRole('checkbox', { name: /no disponible/ })).not.toBeInTheDocument();
  });

  it('sin tools en el entorno lo dice y señala dónde activarlas', () => {
    function Empty() {
      const descriptor = schemaToFields({ type: 'object', properties: { tools: toolsSchema } }, 'LlmStep')[0]!;
      return <PropertyRow descriptor={descriptor} value={undefined} onChange={() => undefined} context={{ profiles: [], prompts: [], tools: [] }} />;
    }
    render(<Empty />);
    expect(screen.getByText(/No hay tools disponibles/)).toHaveTextContent('Configuración → Herramientas');
  });
});

const doc: WorkflowDocumentDto = {
  name: 'tools-doc',
  steps: [{ id: 'ask', type: 'LlmStep', properties: { userPrompt: 'hi', tools: ['read_file', 'borrada'] } }],
};

function Boot({ pkg = 'classify-and-route' }: { pkg?: string }) {
  const { actions } = useWorkflow();
  const { open, current } = usePackages();
  const catalog = useCatalog();
  const env = useEnvironment();
  const started = useRef(false);
  useEffect(() => {
    void open(pkg);
  }, [open, pkg]);
  const ready = !catalog.loading && current !== null && env.environment !== null;
  useEffect(() => {
    if (!ready || started.current) return;
    started.current = true;
    actions.load(doc, null, { fileName: current!.name });
    actions.select('ask');
  }, [ready, actions, current]);
  return null;
}

function Probe({ onDoc }: { onDoc: (d: WorkflowDocumentDto) => void }) {
  const { document } = useWorkflow();
  onDoc(document);
  return null;
}

describe('Inspector con las tools del mock', () => {
  it('lista las tools de getTools, marca la que ya no existe y escribe la selección en el documento', async () => {
    const user = userEvent.setup();
    let current = doc;
    render(
      <AppProviders api={createMockApi({ latencyMs: 0, eventDelayMs: 0 })}>
        <Boot />
        <Probe onDoc={(d) => (current = d)} />
        <Inspector />
      </AppProviders>,
    );
    const row = (await screen.findByRole('button', { name: 'Editar tools' })).closest('[role="row"]');
    expect(row).toHaveTextContent('2 tools');
    const dialog = await openEditor(user, 'tools');
    const group = within(dialog).getByRole('group', { name: 'tools' });
    await waitFor(() => expect(within(group).getByRole('checkbox', { name: 'docs_search' })).toBeInTheDocument());
    expect(within(group).getByRole('checkbox', { name: 'read_file' })).toBeChecked();
    expect(within(group).getByRole('checkbox', { name: 'borrada (no disponible)' })).toBeChecked();
    await user.click(within(group).getByRole('checkbox', { name: 'docs_search' }));
    // Hasta Aceptar el documento no cambia.
    expect((findStep(current, 'ask') as StepNodeDto).properties.tools).toEqual(['read_file', 'borrada']);
    await acceptEditor(user);
    const step = (findStep(current, 'ask') as StepNodeDto).properties.tools;
    expect(step).toEqual(['read_file', 'borrada', 'docs_search']);
    expect(row).toHaveTextContent('3 tools');
  });

  it('con el paquete sin confiar, el diálogo de tools lo explica en vez de «No hay tools» y «Confiar…» abre el diálogo de confianza', async () => {
    const user = userEvent.setup();
    render(
      <AppProviders api={createMockApi({ latencyMs: 0, eventDelayMs: 0, untrusted: ['approval-flow'] })}>
        <Boot pkg="approval-flow" />
        <Inspector />
        <PackagePrompts />
      </AppProviders>,
    );
    const row = (await screen.findByRole('button', { name: 'Editar tools' })).closest('[role="row"]');
    expect(row).toHaveTextContent('2 tools');
    const dialog = await openEditor(user, 'tools');
    expect(within(dialog).getByRole('note')).toHaveTextContent(TOOLS_TRUST_MESSAGE);
    expect(within(dialog).queryByText(/No hay tools disponibles/)).not.toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: 'Confiar…' }));
    expect(await screen.findByText(/confianza|confiar/i, { selector: 'h2' })).toBeInTheDocument();
  });
});
