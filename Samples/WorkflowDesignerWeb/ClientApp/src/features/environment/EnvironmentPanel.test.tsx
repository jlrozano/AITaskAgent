// Panel de entorno sobre la API simulada: proveedores, perfiles, schemas, prompts y guardado único.
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { WorkflowApi } from '../../api/client';
import { createMockApi } from '../../api/mock';
import { mockEnvironment } from '../../api/mockData';
import { mockPackageId } from '../../api/mockPackages';
import type { EnvironmentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { confirmLeave } from '../../shared/hooks/useLeaveGuard';
import { usePackages } from '../../state';
import { EnvironmentPanel } from './EnvironmentPanel';

const PKG = mockPackageId('classify-and-route');

/** Abre un paquete: la configuración es la suya y `useWorkflow()` tiene su documento (aviso de schemas en uso). */
function OpenWorkflow({ name }: { name: string }) {
  const { open } = usePackages();
  useEffect(() => {
    void open(name);
  }, [open, name]);
  return null;
}

function renderPanel(options: { api?: WorkflowApi; workflow?: string } = {}) {
  const api = options.api ?? createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <OpenWorkflow name={options.workflow ?? 'classify-and-route'} />
      <EnvironmentPanel />
    </AppProviders>,
  );
  return { api, user };
}

const status = () => screen.getByRole('status', { name: 'Estado del entorno' });
const save = (user: ReturnType<typeof userEvent.setup>) => user.click(screen.getByRole('button', { name: 'Guardar' }));
const providerOf = async (api: WorkflowApi, name = 'OpenRouterBase') => ((await api.getConfig(PKG)).Providers[name] ?? {}) as Record<string, unknown>;

afterEach(() => vi.restoreAllMocks());

describe('EnvironmentPanel', () => {
  it('muestra las pestañas del paquete (no los plugins, que son globales) y los proveedores del entorno', async () => {
    renderPanel();
    expect(await screen.findByRole('tab', { name: 'Proveedores' })).toBeInTheDocument();
    for (const name of ['Perfiles', 'Schemas', 'Prompts']) expect(screen.getByRole('tab', { name })).toBeInTheDocument();
    expect(screen.queryByRole('tab', { name: 'Plugins' })).not.toBeInTheDocument();
    expect(screen.queryByRole('tab', { name: 'Paquetes NuGet' })).not.toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Plugins instalados' })).toHaveAttribute('href', '#/installed');
    expect(within(screen.getByRole('list', { name: 'Proveedores' })).getByRole('button', { name: 'OpenRouterBase' })).toBeInTheDocument();
    // El esquema de openai da un valor por defecto a BaseUrl: no es obligatoria y no lleva «*».
    expect(screen.getByLabelText('BaseUrl')).toHaveValue('https://openrouter.ai/api/v1');
    expect(status()).toHaveTextContent('Guardado');
  });

  describe('proveedores', () => {
    it('borrar un proveedor referenciado se bloquea y lista los perfiles afectados', async () => {
      const { user } = renderPanel();
      await user.click(await screen.findByRole('button', { name: 'Borrar proveedor' }));
      const dialog = await screen.findByRole('dialog');
      expect(within(dialog).getByText('No se puede borrar el proveedor')).toBeInTheDocument();
      expect(within(dialog).getByText('Perfil Classifier')).toBeInTheDocument();
      expect(within(dialog).getByText('Perfil Writer')).toBeInTheDocument();
      expect(within(dialog).getByText('FallbackProviders (global)')).toBeInTheDocument();
      await user.click(within(dialog).getByRole('button', { name: 'Entendido' }));
      expect(within(screen.getByRole('list', { name: 'Proveedores' })).getByRole('button', { name: 'OpenRouterBase' })).toBeInTheDocument();
      expect(status()).toHaveTextContent('Guardado');
    });

    it('da de alta un proveedor, se valida la BaseUrl que exige su esquema y se guarda con el mock', async () => {
      const { api, user } = renderPanel();
      await user.click(await screen.findByRole('button', { name: 'Añadir proveedor' }));
      // openai (el servicio por defecto) trae BaseUrl por defecto: sin error. openrouter la exige.
      expect(screen.queryByRole('alert')).not.toBeInTheDocument();
      await user.selectOptions(screen.getByLabelText('ServiceType'), 'openrouter');
      expect(status()).toHaveTextContent('Cambios sin guardar');
      expect(screen.getByRole('alert')).toHaveTextContent('Falta la BaseUrl');

      await save(user);
      expect(await providerOf(api, 'NewProvider')).toEqual({});
      expect(status()).toHaveTextContent('Cambios sin guardar');

      await user.type(screen.getByLabelText('BaseUrl *'), 'https://new.test/v1');
      await save(user);
      await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
      expect(await providerOf(api, 'NewProvider')).toMatchObject({ ServiceType: 'openrouter', BaseUrl: 'https://new.test/v1' });
    });

    it('edita la inferencia y los modelos con precios', async () => {
      const { api, user } = renderPanel();
      // Al declarar modelos, los perfiles deben usar uno de ellos: se declaran los dos que usan Classifier y Writer.
      await user.click(await screen.findByRole('button', { name: 'Añadir modelo' }));
      await user.type(screen.getByLabelText('Nombre del modelo 1'), 'openai/gpt-oss-20b');
      await user.click(screen.getByRole('button', { name: 'Añadir modelo' }));
      await user.type(screen.getByLabelText('Nombre del modelo 2'), 'z-ai/glm-5.2:free');
      await user.type(screen.getByLabelText('Entrada 1'), '1.5');
      await user.type(screen.getByLabelText('Salida 1'), '6');
      await user.type(screen.getByLabelText('Temperature'), '0.3');
      await save(user);
      await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
      const provider = await providerOf(api);
      expect(provider.Models).toEqual([{ Name: 'openai/gpt-oss-20b', InputPricePerMillion: 1.5, OutputPricePerMillion: 6 }, { Name: 'z-ai/glm-5.2:free' }]);
      expect(provider.Inference).toEqual({ JsonSupport: true, Temperature: 0.3 });
    });

    it('renombrar un proveedor actualiza los perfiles que lo usan', async () => {
      const { api, user } = renderPanel();
      const name = await screen.findByLabelText('Nombre *');
      await user.clear(name);
      await user.type(name, 'Router');
      await save(user);
      await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
      const env = await api.getConfig(PKG);
      expect(Object.keys(env.Providers)).toEqual(['Router']);
      expect(env.Profiles.Classifier?.Provider).toBe('Router');
      expect(env.FallbackProviders?.[0]?.Provider).toBe('Router');
    });
  });

  describe('clave API', () => {
    /** Mock con una clave ya guardada: GET devuelve el centinela, como el servidor. */
    async function savedKeyApi() {
      const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
      await api.openPackage(PKG);
      const env = await api.getConfig(PKG);
      await api.saveConfig(PKG, { ...env, Providers: { ...env.Providers, OpenRouterBase: { ...env.Providers.OpenRouterBase!, ApiKey: 'sk-original' } } });
      expect((await providerOf(api)).ApiKey).toBe('********');
      return api;
    }

    it('una referencia ${VARIABLE} se ve en claro, sin avisos ni diálogo', async () => {
      const { user } = renderPanel();
      const key = await screen.findByLabelText('Clave API');
      expect(key).toHaveValue('${OPENROUTER_API_KEY}');
      expect(key).toHaveAttribute('type', 'text');
      await user.clear(key);
      await user.type(key, '${{GROQ_API_KEY}');
      expect(key).toHaveValue('${GROQ_API_KEY}');
      expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    });

    it('un secreto se teclea en un campo de contraseña sin botón de mostrar, se envía tal cual y después solo queda «Clave guardada»', async () => {
      const { api, user } = renderPanel();
      const key = await screen.findByLabelText('Clave API');
      await user.clear(key);
      await user.type(key, 'sk-secreto-123');
      expect(key).toHaveAttribute('type', 'password');
      expect(key).toHaveAttribute('autocomplete', 'new-password');
      expect(screen.queryByRole('button', { name: /mostrar|ver/i })).not.toBeInTheDocument();
      expect(screen.queryByRole('alert')).not.toBeInTheDocument();

      const sent: EnvironmentDto[] = [];
      const real = api.saveConfig;
      api.saveConfig = (id, env) => {
        sent.push(structuredClone(env));
        return real(id, env);
      };
      await save(user);
      await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
      expect(sent[0]!.Providers.OpenRouterBase!.ApiKey).toBe('sk-secreto-123');
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();

      expect(await screen.findByText('Clave guardada')).toBeInTheDocument();
      expect(screen.queryByLabelText('Clave API')).not.toBeInstanceOf(HTMLInputElement);
      expect(document.body.innerHTML).not.toContain('sk-secreto-123');
      expect((await providerOf(api)).ApiKey).toBe('********');
    });

    it('con una clave guardada no se ve nada, no cuenta como cambio y se reenvía como «sin cambios»', async () => {
      const api = await savedKeyApi();
      const { user } = renderPanel({ api });
      expect(await screen.findByText('Clave guardada')).toBeInTheDocument();
      expect(screen.getByText('••••••••')).toBeInTheDocument();
      expect(document.body.innerHTML).not.toContain('sk-original');
      expect(status()).toHaveTextContent('Guardado');

      await user.type(screen.getByLabelText('BaseUrl'), '/x');
      const sent: EnvironmentDto[] = [];
      const real = api.saveConfig;
      api.saveConfig = (id, env) => {
        sent.push(structuredClone(env));
        return real(id, env);
      };
      await save(user);
      await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
      expect(sent[0]!.Providers.OpenRouterBase!.ApiKey).toBe('********');
    });

    it('«Cambiar» muestra el campo vacío y «Cancelar» recupera la clave guardada', async () => {
      const { user } = renderPanel({ api: await savedKeyApi() });
      await user.click(await screen.findByRole('button', { name: 'Cambiar clave API' }));
      const key = screen.getByLabelText('Clave API');
      expect(key).toHaveValue('');
      expect(key).toHaveAttribute('type', 'password');
      await user.type(key, 'otra');
      expect(status()).toHaveTextContent('Cambios sin guardar');
      await user.click(screen.getByRole('button', { name: 'Cancelar' }));
      expect(screen.getByText('Clave guardada')).toBeInTheDocument();
      expect(status()).toHaveTextContent('Guardado');
    });
  });

  describe('perfiles', () => {
    it('el modelo de un perfil sale del proveedor y la validación cruzada marca el que no existe', async () => {
      const { user } = renderPanel();
      await user.click(await screen.findByRole('button', { name: 'Añadir modelo' }));
      await user.type(screen.getByLabelText('Nombre del modelo 1'), 'gpt-x');
      await user.click(screen.getByRole('tab', { name: 'Perfiles' }));

      const form = await screen.findByRole('form', { name: 'Perfil Classifier' });
      expect(within(form).getByRole('alert')).toHaveTextContent('no declara');
      // Combobox: solo se elige de la lista del proveedor; el valor guardado que no está en ella se conserva y se avisa.
      const model = within(form).getByRole('combobox', { name: 'Modelo' });
      expect(model).toHaveValue('openai/gpt-oss-20b');
      expect(within(form).getByText(/no está en la lista de modelos de «OpenRouterBase»/)).toBeInTheDocument();
      await user.click(model);
      expect(within(screen.getByRole('listbox')).getAllByRole('option').map((o) => o.textContent)).toEqual(['gpt-x']);
      await user.click(screen.getByRole('option', { name: 'gpt-x' }));
      expect(model).toHaveValue('gpt-x');
      expect(within(form).queryByRole('alert')).not.toBeInTheDocument();
    });

    it('un perfil con un proveedor inexistente bloquea el guardado', async () => {
      const { api, user } = renderPanel();
      await user.click(await screen.findByRole('tab', { name: 'Perfiles' }));
      await screen.findByRole('form', { name: 'Perfil Classifier' });
      await user.click(screen.getByRole('button', { name: 'Añadir perfil' }));
      expect(screen.getByRole('form', { name: 'Perfil NewProfile' })).toBeInTheDocument();
      // Proveedor vaciado: error de perfil → proveedor.
      await user.selectOptions(within(screen.getByRole('form', { name: 'Perfil NewProfile' })).getByLabelText('Proveedor'), '');
      await save(user);
      expect(within(screen.getByRole('form', { name: 'Perfil NewProfile' })).getByRole('alert')).toHaveTextContent('no tiene proveedor');
      expect((await api.getConfig(PKG)).Profiles.NewProfile).toBeUndefined();
    });

    it('cambia el DefaultProfile y guarda', async () => {
      const { api, user } = renderPanel();
      await user.click(await screen.findByRole('tab', { name: 'Perfiles' }));
      await user.selectOptions(await screen.findByLabelText('DefaultProfile'), 'Writer');
      await save(user);
      await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
      expect((await api.getConfig(PKG)).DefaultProfile).toBe('Writer');
    });

    it('un perfil con SystemPrompt de una configuración antigua avisa, no lo edita y lo conserva al guardar', async () => {
      const real = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
      const legacy = { ...mockEnvironment, Profiles: { ...mockEnvironment.Profiles, Classifier: { ...mockEnvironment.Profiles.Classifier!, SystemPrompt: 'You classify.' } } };
      const saved: EnvironmentDto[] = [];
      const api: WorkflowApi = { ...real, getConfig: async () => legacy, saveConfig: async (_id, config) => (saved.push(config), []) };
      const { user } = renderPanel({ api });
      await user.click(await screen.findByRole('tab', { name: 'Perfiles' }));
      const form = await screen.findByRole('form', { name: 'Perfil Classifier' });
      expect(within(form).getByRole('note')).toHaveTextContent('Este perfil trae SystemPrompt de una configuración antigua');
      expect(within(form).queryByLabelText('SystemPrompt')).not.toBeInTheDocument();
      expect(within(form).queryByLabelText('Usar plantilla como SystemPrompt')).not.toBeInTheDocument();
      await user.selectOptions(screen.getByLabelText('DefaultProfile'), 'Writer');
      await save(user);
      await waitFor(() => expect(saved).toHaveLength(1));
      expect(saved[0]!.Profiles.Classifier).toMatchObject({ SystemPrompt: 'You classify.' });
    });
  });

  describe('schemas', () => {
    it('valida el parseo y la forma de JSON Schema y bloquea el guardado', async () => {
      const { api, user } = renderPanel();
      await user.click(await screen.findByRole('tab', { name: 'Schemas' }));
      const editor = await screen.findByLabelText('Contenido del schema Classification');
      await waitFor(() => expect((editor as HTMLTextAreaElement).value).toContain('"properties"'));

      fireEvent.change(editor, { target: { value: '{oops' } });
      expect(screen.getByRole('alert')).toHaveTextContent('JSON no válido');
      fireEvent.change(editor, { target: { value: '[1, 2]' } });
      expect(screen.getByRole('alert')).toHaveTextContent('debe ser un objeto');
      await save(user);
      expect(await api.getSchema(PKG, 'Classification')).toMatchObject({ type: 'object' });

      fireEvent.change(editor, { target: { value: '{"type":"object","properties":{"x":{"type":"string"}}}' } });
      expect(editor).not.toHaveAttribute('aria-invalid');
      await user.click(screen.getByRole('button', { name: 'Formatear Classification' }));
      expect((editor as HTMLTextAreaElement).value).toContain('\n  "type": "object"');
      await save(user);
      await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
      expect(await api.getSchema(PKG, 'Classification')).toEqual({ type: 'object', properties: { x: { type: 'string' } } });
    });

    it('da de alta un schema nuevo y valida el nombre', async () => {
      const { api, user } = renderPanel();
      await user.click(await screen.findByRole('tab', { name: 'Schemas' }));
      await user.type(screen.getByLabelText('Nombre del nuevo schema'), '../x');
      await user.click(screen.getByRole('button', { name: 'Añadir schema' }));
      expect(screen.getByRole('alert')).toHaveTextContent('Usa letras');
      await user.clear(screen.getByLabelText('Nombre del nuevo schema'));
      await user.type(screen.getByLabelText('Nombre del nuevo schema'), 'Invoice');
      await user.click(screen.getByRole('button', { name: 'Añadir schema' }));
      expect(await screen.findByLabelText('Contenido del schema Invoice')).toBeInTheDocument();
      await save(user);
      await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
      expect(await api.listSchemas(PKG)).toContain('Invoice');
    });

    it('borrar un schema usado por un step del documento abierto pide confirmación', async () => {
      const { api, user } = renderPanel({ workflow: 'classify-and-route' });
      await user.click(await screen.findByRole('tab', { name: 'Schemas' }));
      await screen.findByLabelText('Contenido del schema Classification');
      await waitFor(async () => {
        await user.click(screen.getByRole('button', { name: 'Borrar schema' }));
        expect(screen.queryByRole('dialog')).toBeInTheDocument();
      });
      const dialog = screen.getByRole('dialog');
      expect(within(dialog).getByText(/Step «classify» \(outputSchema\)/)).toBeInTheDocument();
      await user.click(within(dialog).getByRole('button', { name: 'Cancelar' }));
      expect(status()).toHaveTextContent('Guardado');

      await user.click(screen.getByRole('button', { name: 'Borrar schema' }));
      await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Borrar de todos modos' }));
      expect(within(screen.getByRole('list', { name: 'Schemas' })).queryByRole('button', { name: 'Classification' })).not.toBeInTheDocument();
      expect(await api.listSchemas(PKG)).toContain('Classification');
      await save(user);
      await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
      expect(await api.listSchemas(PKG)).not.toContain('Classification');
    });

    it('borrar un schema sin usos no pregunta', async () => {
      // support-chat no usa el schema Classification.
      const { user } = renderPanel({ workflow: 'support-chat' });
      await user.click(await screen.findByRole('tab', { name: 'Schemas' }));
      await screen.findByLabelText('Contenido del schema Classification');
      await user.click(screen.getByRole('button', { name: 'Borrar schema' }));
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
      expect(status()).toHaveTextContent('Cambios sin guardar');
    });
  });

  describe('prompts', () => {
    it('detecta las variables {{ ... }}, avisa de llaves sin pareja y guarda', async () => {
      const { api, user } = renderPanel();
      await user.click(await screen.findByRole('tab', { name: 'Prompts' }));
      await user.type(screen.getByLabelText('Nombre del nuevo prompt'), 'greet');
      await user.click(screen.getByRole('button', { name: 'Añadir prompt' }));
      const editor = await screen.findByLabelText('Contenido del prompt greet');
      fireEvent.change(editor, { target: { value: 'Hola {{ input.name }}, {{context.topic}} y {{input.name}}' } });
      expect(screen.getByText('{{ input.name }}')).toBeInTheDocument();
      expect(screen.getByText('{{ context.topic }}')).toBeInTheDocument();
      expect(screen.queryByRole('alert')).not.toBeInTheDocument();
      fireEvent.change(editor, { target: { value: 'Hola {{ roto' } });
      expect(screen.getByRole('alert')).toHaveTextContent('sin pareja');

      fireEvent.change(editor, { target: { value: 'Hola {{ input.name }}' } });
      await save(user);
      await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
      expect((await api.getPrompt(PKG, 'greet')).text).toBe('Hola {{ input.name }}');
    });

    it('lista los prompts existentes y carga su texto', async () => {
      const { user } = renderPanel();
      await user.click(await screen.findByRole('tab', { name: 'Prompts' }));
      const list = screen.getByRole('list', { name: 'Prompts' });
      expect(within(list).getAllByRole('button').map((b) => b.textContent)).toEqual(['classify', 'summarize']);
      await waitFor(() => expect((screen.getByLabelText('Contenido del prompt classify') as HTMLTextAreaElement).value).toContain('Classify the following request.'));
    });
  });

  describe('guardado', () => {
    it('descartar cambios restaura el borrador y el estado', async () => {
      const { user } = renderPanel();
      const temp = await screen.findByLabelText('Temperature');
      await user.type(temp, '0.9');
      expect(status()).toHaveTextContent('Cambios sin guardar');
      await user.click(screen.getByRole('button', { name: 'Descartar cambios' }));
      expect(status()).toHaveTextContent('Guardado');
      expect(screen.getByLabelText('Temperature')).toHaveValue(null);
    });

    it('un fallo del backend deja el estado en error y conserva los cambios', async () => {
      const real = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
      const api: WorkflowApi = { ...real, saveConfig: () => Promise.reject(new Error('disco lleno')) };
      const { user } = renderPanel({ api });
      await user.type(await screen.findByLabelText('Temperature'), '0.9');
      await save(user);
      await waitFor(() => expect(status()).toHaveTextContent('Error al guardar'));
      expect(screen.getAllByRole('alert').some((a) => /disco lleno/.test(a.textContent ?? ''))).toBe(true);
      expect(screen.getByLabelText('Temperature')).toHaveValue(0.9);
      expect(screen.getByRole('button', { name: 'Guardar' })).toBeEnabled();
    });

    it('avisa al salir con cambios pendientes y no avisa sin ellos', async () => {
      const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false);
      const { user } = renderPanel();
      await screen.findByRole('tab', { name: 'Proveedores' });
      expect(confirmLeave()).toBe(true);
      expect(confirm).not.toHaveBeenCalled();

      await user.type(screen.getByLabelText('Temperature'), '0.9');
      const event = new Event('beforeunload', { cancelable: true });
      window.dispatchEvent(event);
      expect(event.defaultPrevented).toBe(true);
      expect(confirmLeave()).toBe(false);
      expect(confirm).toHaveBeenCalledTimes(1);

      await save(user);
      await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
      expect(confirmLeave()).toBe(true);
      expect(confirm).toHaveBeenCalledTimes(1);
    });

    it('el entorno que envía conserva claves que el editor no conoce', async () => {
      const { api, user } = renderPanel();
      await user.type(await screen.findByLabelText('Temperature'), '0.5');
      await save(user);
      await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
      const env = await api.getConfig(PKG);
      expect(env.Profiles.Writer).toEqual(mockEnvironment.Profiles.Writer);
      expect(env.Providers.OpenRouterBase).toMatchObject({ ServiceType: 'openai', BaseUrl: 'https://openrouter.ai/api/v1', ApiKey: '${OPENROUTER_API_KEY}' });
    });
  });
});
