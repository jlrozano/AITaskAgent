// Vista `#/installed` «Plugins instalados»: una sola lista con origen, estado, carpeta, hash, ámbito y las secciones plegables de lo que aporta
// cada plugin; el bloque de problemas, «Dónde se instalan» y el contador de la cabecera. Sobre la API simulada en su estado de demostración.
import { render, screen, waitFor, within } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { createMockApi, type MockApiOptions } from '../../api/mock';
import type { PluginListDto } from '../../api/types';
import { AppHeader } from '../../app/AppHeader';
import { AppProviders } from '../../app/providers';
import { StepPalette } from '../palette';
import { PluginsView } from './PluginsView';

function mount(options: MockApiOptions = { plugins: { demo: true } }, wrap?: (api: ReturnType<typeof createMockApi>) => void) {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
  wrap?.(api);
  render(
    <AppProviders api={api}>
      <AppHeader route={{ view: 'installed', package: null }} navigate={vi.fn()} />
      <PluginsView />
      <StepPalette />
    </AppProviders>,
  );
  return api;
}

/** El botón «Plugins instalados (N)» de la cabecera (el texto del contador va en un `span` con su propio título). */
const headerButton = () => screen.getByRole('button', { name: /Plugins instalados/ });

const card = async (id: string) => screen.findByRole('listitem', { name: `Plugin ${id}` });

describe('Plugins instalados: la lista', () => {
  it('una sola lista con plugins de carpeta y de NuGet, cada uno con su insignia de origen y de estado', async () => {
    mount();
    const cards = within(await screen.findByRole('region', { name: 'Plugins instalados' })).getAllByRole('listitem', { name: /^Plugin / });
    expect(cards.map((c) => c.getAttribute('aria-label'))).toEqual(['Plugin Broken.Tools', 'Plugin ExamplePlugin', 'Plugin Plain.Steps', 'Plugin Acme.Steps', 'Plugin CodebaseAnalysis']);

    const ca = await card('CodebaseAnalysis');
    expect(ca).toHaveAttribute('data-origin', 'folder');
    expect(within(ca).getByText('Carpeta', { selector: '.pl-badge' })).toBeInTheDocument();
    expect(within(ca).getByText('Cargado')).toBeInTheDocument();
    expect(ca).toHaveTextContent('C:\\mock\\workspace\\plugins\\CodebaseAnalysis');
    expect(ca).toHaveTextContent('carpeta «plugins» del workspace');
    expect(ca).toHaveTextContent(/SHA-512\s*sha512-[0-9a-zA-Z]{12}…\s*\(del árbol de la carpeta\)/);

    const acme = await card('Acme.Steps');
    expect(acme).toHaveAttribute('data-origin', 'nuget');
    expect(within(acme).getByText('NuGet', { selector: '.pl-badge' })).toBeInTheDocument();
    expect(acme).toHaveTextContent('(del .nupkg)');
    expect(within(acme).queryByText('Ámbito')).not.toBeInTheDocument();
  });

  it('los cuatro estados: Cargado, Pendiente de confianza (con «Revisar»), Error (con su mensaje) y Reinicio necesario', async () => {
    mount();
    expect(within(await card('Acme.Steps')).getByText('Cargado')).toBeInTheDocument();

    const pending = await card('ExamplePlugin');
    expect(within(pending).getByText('Pendiente de confianza')).toBeInTheDocument();
    expect(within(pending).getByRole('button', { name: 'Revisar' })).toBeInTheDocument();
    expect(within(pending).queryByRole('button', { name: /Quitar/ })).not.toBeInTheDocument();

    const broken = await card('Broken.Tools');
    expect(within(broken).getByText('Error')).toBeInTheDocument();
    const alert = within(broken).getByRole('alert');
    expect(alert).toHaveAttribute('data-code', 'collision');
    expect(alert).toHaveTextContent("Step tag 'GroupStep' of plugin 'Broken.Tools'");

    const restart = await card('Plain.Steps');
    expect(within(restart).getByText('Reinicio necesario')).toBeInTheDocument();
    expect(restart).toHaveTextContent('Reinicia el backend para cargar la 1.1.0 (ahora está cargada la 1.0.0).');
  });

  it('las secciones plegables cuentan lo que aporta: pasos (tag y tipo), tools, hooks por tipo, tipos de respuesta, plantillas, avisos y notas', async () => {
    mount();
    const ca = await card('CodebaseAnalysis');
    for (const title of ['Pasos (3)', 'Tools (3)', 'Hooks y validadores (3)', 'Tipos de respuesta (2)', 'Plantillas', 'Configuración', 'Avisos y notas (2)']) {
      expect(within(ca).getByText(title, { selector: 'summary' })).toBeInTheDocument();
    }
    const steps = within(ca).getByRole('list', { name: 'Steps de CodebaseAnalysis' });
    expect(steps).toHaveTextContent('AnalyzeRepo');
    expect(steps).toHaveTextContent('CodebaseAnalysis.Designer.Steps.AnalyzeRepoStep');
    expect(within(steps).getAllByText('En la paleta')).toHaveLength(3);
    expect(within(ca).getByRole('list', { name: 'Tools de CodebaseAnalysis' })).toHaveTextContent('analysis_graph');
    const hooks = within(ca).getByRole('list', { name: 'Hooks de CodebaseAnalysis' });
    expect(hooks).toHaveTextContent('CodebaseAnalysis.AuditorToolLimit');
    expect(within(hooks).getByText('Hook')).toBeInTheDocument();
    expect(within(hooks).getByText('Validador de paso')).toBeInTheDocument();
    expect(within(hooks).getByText('Validador de resultado')).toBeInTheDocument();
    expect(within(ca).getByRole('list', { name: 'Tipos de respuesta de CodebaseAnalysis' })).toHaveTextContent('AnalysisSummary');
    expect(within(ca).getByRole('list', { name: 'Avisos de CodebaseAnalysis' })).toHaveTextContent('Usa extension.json: renómbralo a plugin.json');
    expect(within(ca).getByRole('list', { name: 'Notas de CodebaseAnalysis' })).toHaveTextContent('Ensamblados propios');
    // Un plugin sin plantillas ni configuración no pinta esas secciones.
    const plain = await card('Plain.Steps');
    expect(within(plain).queryByText('Plantillas', { selector: 'summary' })).not.toBeInTheDocument();
    expect(within(plain).queryByText('Configuración', { selector: 'summary' })).not.toBeInTheDocument();
  });

  it('la configuración pinta el esquema con SchemaTree y enmascara los campos x-secret', async () => {
    mount();
    const ca = await card('CodebaseAnalysis');
    expect(ca).toHaveTextContent('Plugins.CodebaseAnalysis');
    expect(ca).toHaveTextContent('sube a la raíz: CodebaseAnalysis, JavaAnalyzer, DotNetEnricher');
    expect(within(ca).getByText('Neo4jUrl')).toBeInTheDocument();
    expect(ca).toHaveTextContent('bolt://localhost:7687');
    const password = within(ca).getByText('Neo4jPassword').closest('li')!;
    expect(password).toHaveTextContent('secreto');
    expect(password).toHaveTextContent('••••••••');
    expect(ca).not.toHaveTextContent('neo4j-demo');
  });

  it('los pasos de un plugin cargado están en la paleta con la insignia «Plugin» (el id, de tooltip) y el enlace a esta vista', async () => {
    mount();
    const button = await screen.findByRole('button', { name: /AnalyzeRepo/ });
    expect(within(button).getByText('Plugin')).toHaveAttribute('title', 'CodebaseAnalysis');
    expect(screen.getByRole('link', { name: '¿De dónde vienen estos pasos?' })).toHaveAttribute('href', '#/installed');
  });
});

describe('Plugins instalados: problemas, rutas y contador', () => {
  it('un problema del registro sale en el bloque rojo; el de un plugin que ya lo cuenta en su tarjeta no se repite', async () => {
    mount({ plugins: { demo: true } }, (api) => {
      const original = api.getPlugins.bind(api);
      api.getPlugins = async (): Promise<PluginListDto> => {
        const list = await original();
        return {
          ...list,
          problems: [
            { id: null, code: 'store-corrupt', message: 'plugins.json was unreadable.' },
            { id: 'Broken.Tools', code: 'collision', message: 'ya está en su tarjeta' },
            { id: 'ExamplePlugin', code: 'not-approved', message: 'ya está en su tarjeta' },
          ],
        };
      };
    });
    const block = await screen.findByRole('alert', { name: 'Problemas de los plugins' });
    expect(within(block).getAllByRole('listitem')).toHaveLength(1);
    expect(block).toHaveTextContent('El registro de plugins estaba dañado');
    expect(block).toHaveTextContent('plugins.json was unreadable.');
  });

  it('sin problemas no hay bloque rojo', async () => {
    mount();
    await card('Acme.Steps');
    expect(screen.queryByRole('alert', { name: 'Problemas de los plugins' })).not.toBeInTheDocument();
  });

  it('«Dónde se instalan»: carpetas de plugins, registro, caché, repositorio local y el comando para publicar CodebaseAnalysis', async () => {
    mount();
    const where = await screen.findByRole('region', { name: 'Dónde se instalan' });
    expect(within(where).getByRole('list', { name: 'Carpetas de plugins' })).toHaveTextContent('C:\\mock\\workspace\\plugins');
    expect(where).toHaveTextContent('C:\\Program Files\\WorkflowDesigner\\plugins');
    expect(where).toHaveTextContent('no existe todavía');
    // La raíz heredada `extensions` no se etiqueta como carpeta «plugins» del workspace.
    const legacy = within(within(where).getByRole('list', { name: 'Carpetas de plugins' })).getByText('C:\\mock\\workspace\\extensions').closest('li')!;
    expect(legacy).toHaveTextContent('raíz heredada «extensions» (legada, detectada con aviso)');
    expect(legacy).not.toHaveTextContent('carpeta «plugins» del workspace');
    const nuget = within(where).getByRole('list', { name: 'Carpetas de NuGet' });
    expect(nuget).toHaveTextContent('C:\\mock\\data\\plugins');
    expect(nuget).toHaveTextContent('C:\\mock\\data\\nuget');
    expect(nuget).toHaveTextContent('C:\\mock\\data\\nuget-repo');
    // Con CodebaseAnalysis ya instalado, el comando es para actualizar.
    expect(where).toHaveTextContent('Para actualizar el plugin de CodebaseAnalysis');
    expect(where).toHaveTextContent('dotnet publish Samples/CodebaseAnalysis.Designer -c Release -o "C:\\mock\\workspace\\plugins\\CodebaseAnalysis"');
  });

  it('sin plugins: lista vacía, comando para instalar CodebaseAnalysis y el botón de la cabecera sin contador de problemas', async () => {
    mount({});
    expect(await screen.findByText(/^No hay plugins\./)).toBeInTheDocument();
    expect(screen.getByRole('region', { name: 'Dónde se instalan' })).toHaveTextContent('Para instalar el plugin de CodebaseAnalysis');
    await waitFor(() => expect(headerButton()).toHaveTextContent('Plugins instalados (0)'));
  });

  it('el botón de la cabecera cuenta los plugins y marca ⚠ si alguno falla, espera confianza o pide reinicio', async () => {
    mount();
    await waitFor(() => expect(headerButton()).toHaveTextContent('Plugins instalados (5 ⚠)'));
    expect(within(headerButton()).getByTitle(/3 con problemas, pendientes de confianza o a la espera de reinicio/)).toBeInTheDocument();
    expect(await screen.findByText(/5 plugins · 3 con problemas, pendientes de confianza o a la espera de reinicio/)).toBeInTheDocument();
  });

  it('con todo cargado el contador no lleva ⚠', async () => {
    mount({ plugins: { installed: ['Acme.Steps', 'Plain.Steps'] } });
    await waitFor(() => expect(headerButton()).toHaveTextContent('Plugins instalados (2)'));
    expect(headerButton()).not.toHaveTextContent('⚠');
  });
});
