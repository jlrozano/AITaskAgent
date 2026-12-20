// Pestaña «Tiempos», tipo de servicio como desplegable y modelos consultados al proveedor, sobre la API simulada.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ApiError, type WorkflowApi } from '../../api/client';
import { createMockApi } from '../../api/mock';
import { mockPackageId } from '../../api/mockPackages';
import type { EnvironmentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { OpenPackage } from '../../test/OpenPackage';
import { EnvironmentPanel } from './EnvironmentPanel';

const PKG = mockPackageId('classify-and-route');

function renderPanel(api: WorkflowApi = createMockApi({ latencyMs: 0, eventDelayMs: 0 })) {
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <OpenPackage name="classify-and-route" />
      <EnvironmentPanel />
    </AppProviders>,
  );
  return { api, user };
}

const status = () => screen.getByRole('status', { name: 'Estado del entorno' });
const openTab = async (user: ReturnType<typeof userEvent.setup>, name: string) => user.click(await screen.findByRole('tab', { name }));
const save = (user: ReturnType<typeof userEvent.setup>) => user.click(screen.getByRole('button', { name: 'Guardar' }));
const configOf = async (api: WorkflowApi) => (await api.getConfig(PKG)) as EnvironmentDto;

/** Un paquete con la configuración dada ya guardada (para probar lo que trae de antes). */
async function withConfig(change: (config: EnvironmentDto) => void): Promise<WorkflowApi> {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  await api.openPackage(PKG);
  const config = structuredClone(await api.getConfig(PKG));
  change(config);
  await api.saveConfig(PKG, config);
  return api;
}

describe('pestaña Tiempos', () => {
  it('muestra los valores por defecto del servidor y una fila por tipo de step, los de LLM primero', async () => {
    const { user } = renderPanel();
    await openTab(user, 'Tiempos');
    expect(await screen.findByLabelText('Workflow completo (s)')).toHaveAttribute('placeholder', '1800');
    expect(screen.getByLabelText('Step por defecto (s)')).toHaveAttribute('placeholder', '300');
    const llm = screen.getByLabelText('LlmStep (s)');
    const group = screen.getByLabelText('GroupStep (s)');
    // Los de LLM salen antes que los de flujo.
    expect(llm.compareDocumentPosition(group) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    // Un contenedor sin valor propio hereda el límite del workflow; el resto, el de step.
    expect(group).toHaveAttribute('placeholder', '1800');
    expect(llm).toHaveAttribute('placeholder', '300');
    // El límite por llamada a herramienta es opcional: vacío no tiene valor por defecto.
    expect(screen.getByLabelText('Llamada a herramienta (s)')).toHaveAttribute('placeholder', 'sin límite');
    expect(screen.getByText(/AITaskAgent:Timeouts:DefaultToolTimeout/)).toBeInTheDocument();
    expect(screen.queryByText(/no lo lee nada/)).not.toBeInTheDocument();
  });

  it('guardar escribe Timeouts en segundos y lo que se deja vacío no se escribe', async () => {
    const { api, user } = renderPanel();
    await openTab(user, 'Tiempos');
    await user.type(await screen.findByLabelText('Workflow completo (s)'), '900');
    await user.type(screen.getByLabelText('LlmStep (s)'), '600');
    await user.type(screen.getByLabelText('ScriptStep (s)'), '20');
    await user.type(screen.getByLabelText('Llamada a herramienta (s)'), '90');
    expect(status()).toHaveTextContent('Cambios sin guardar');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect((await configOf(api)).Timeouts).toEqual({ DefaultWorkflowTimeout: 900, DefaultToolTimeout: 90, Steps: { LlmStep: 600, ScriptStep: 20 } });

    await user.clear(screen.getByLabelText('ScriptStep (s)'));
    await user.clear(screen.getByLabelText('Llamada a herramienta (s)'));
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect((await configOf(api)).Timeouts).toEqual({ DefaultWorkflowTimeout: 900, Steps: { LlmStep: 600 } });
  });

  it('un valor que no es entero positivo se señala y bloquea el guardado', async () => {
    const { api, user } = renderPanel();
    await openTab(user, 'Tiempos');
    await user.type(await screen.findByLabelText('Step por defecto (s)'), '0');
    expect(await screen.findByText(/Límite por step: un número entero de segundos entre 1 y 86400/)).toBeInTheDocument();
    await user.clear(screen.getByLabelText('LlmStep (s)'));
    await user.type(screen.getByLabelText('LlmStep (s)'), '1.5');
    expect(screen.getByText(/Límite de LlmStep: un número entero/)).toBeInTheDocument();
    await save(user);
    expect((await configOf(api)).Timeouts).toBeUndefined();
  });

  it('un tipo de step guardado que el motor no tiene se muestra con aviso y se conserva', async () => {
    const api = await withConfig((c) => {
      c.Timeouts = { Steps: { OldStep: 12 } };
    });
    const { user } = renderPanel(api);
    await openTab(user, 'Tiempos');
    expect(await screen.findByLabelText('OldStep (s)')).toHaveValue(12);
    expect(screen.getByText(/No es un tipo de step de este motor/)).toBeInTheDocument();
    await user.type(screen.getByLabelText('Step por defecto (s)'), '60');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect((await configOf(api)).Timeouts).toEqual({ DefaultStepTimeout: 60, Steps: { OldStep: 12 } });
  });

  it('la inactividad del streaming se edita en la inferencia del proveedor', async () => {
    const { api, user } = renderPanel();
    await user.type(await screen.findByLabelText('StreamingInactivityTimeoutSeconds'), '45');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect(((await configOf(api)).Providers.OpenRouterBase?.Inference as Record<string, unknown>).StreamingInactivityTimeoutSeconds).toBe(45);
  });
});

describe('ServiceType', () => {
  it('es un desplegable con los tipos del servidor y «Añadir proveedor» propone openai', async () => {
    const { api, user } = renderPanel();
    const select = await screen.findByLabelText('ServiceType');
    expect(within(select).getAllByRole('option').map((o) => o.textContent)).toEqual(['(el nombre del proveedor)', 'openai', 'openrouter', 'azure-openai', 'gemini', 'claude-code']);
    expect(select).toHaveValue('openai');

    await user.click(screen.getByRole('button', { name: 'Añadir proveedor' }));
    const form = screen.getByRole('form', { name: 'Proveedor NewProvider' });
    expect(within(form).getByLabelText('ServiceType')).toHaveValue('openai');
    await user.selectOptions(within(form).getByLabelText('ServiceType'), 'gemini');
    await user.type(within(form).getByLabelText('BaseUrl'), 'https://g.test');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect((await configOf(api)).Providers.NewProvider).toMatchObject({ ServiceType: 'gemini' });
  });

  it('un tipo desconocido ya guardado se muestra, se avisa y no se pierde', async () => {
    const api = await withConfig((c) => {
      c.Providers.OpenRouterBase!.ServiceType = 'anthropic';
    });
    const { user } = renderPanel(api);
    const select = await screen.findByLabelText('ServiceType');
    expect(select).toHaveValue('anthropic');
    expect(within(select).getByRole('option', { name: 'anthropic (desconocido)' })).toBeInTheDocument();
    expect(screen.getByText(/«anthropic» no es un servicio registrado en este motor/)).toBeInTheDocument();
    // Es un aviso, no un error: se puede guardar y se conserva.
    await user.type(screen.getByLabelText('BaseUrl *'), '/x');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect((await configOf(api)).Providers.OpenRouterBase?.ServiceType).toBe('anthropic');
  });
});

describe('Actualizar modelos', () => {
  it('rellena Models con los del proveedor sin perder los de los perfiles y los perfiles eligen de esa lista con filtro', async () => {
    const { api, user } = renderPanel();
    const refresh = await screen.findByRole('button', { name: 'Actualizar modelos' });
    expect(refresh).toBeEnabled();
    await user.click(refresh);
    expect(await screen.findByText(/modelos en la lista/)).toBeInTheDocument();
    // Los dos modelos que usan los perfiles ya existentes siguen ahí, aunque la lista del proveedor no los traiga todos.
    expect(screen.getByLabelText('Nombre del modelo 1')).toBeInTheDocument();
    expect(status()).toHaveTextContent('Cambios sin guardar');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    const names = ((await configOf(api)).Providers.OpenRouterBase?.Models as { Name: string }[]).map((m) => m.Name);
    expect(names).toEqual(expect.arrayContaining(['openai/gpt-oss-20b', 'z-ai/glm-5.2:free', 'meta-llama/llama-3.3-70b-instruct:free', 'mistralai/mistral-small-3.2']));

    await user.click(screen.getByRole('tab', { name: 'Perfiles' }));
    const form = await screen.findByRole('form', { name: 'Perfil Classifier' });
    const model = within(form).getByRole('combobox', { name: 'Modelo' });
    await user.click(model);
    await user.clear(model);
    await user.type(model, 'mistral');
    await user.keyboard('{Enter}');
    expect(model).toHaveValue('mistralai/mistral-small-3.2');
    expect(within(form).queryByRole('alert')).not.toBeInTheDocument();
  });

  it('está desactivado con cambios sin guardar y con un servicio que no lista modelos', async () => {
    const { user } = renderPanel();
    const refresh = await screen.findByRole('button', { name: 'Actualizar modelos' });
    await user.type(screen.getByLabelText('MaxTokens'), '5');
    expect(refresh).toBeDisabled();
    expect(screen.getByText(/Guarda los cambios de la configuración primero/)).toBeInTheDocument();
    await user.clear(screen.getByLabelText('MaxTokens'));
    expect(refresh).toBeEnabled();
    await user.selectOptions(screen.getByLabelText('ServiceType'), 'azure-openai');
    expect(screen.getByRole('button', { name: 'Actualizar modelos' })).toBeDisabled();
    expect(screen.getAllByText(/no permite listar sus modelos/).length).toBeGreaterThan(0);
  });

  it('si la consulta falla se dice por qué y los modelos se pueden añadir a mano', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    vi.spyOn(api, 'listProviderModels').mockRejectedValue(new ApiError(502, 'The provider rejected the API key (HTTP 401).', [], { code: 'models_unauthorized' }));
    const { user } = renderPanel(api);
    await user.click(await screen.findByRole('button', { name: 'Actualizar modelos' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('The provider rejected the API key (HTTP 401). Los modelos se pueden añadir a mano.');
    expect(status()).toHaveTextContent('Guardado');
    await user.click(screen.getByRole('button', { name: 'Añadir modelo' }));
    await user.type(screen.getByLabelText('Nombre del modelo 1'), 'manual-model');
    expect(status()).toHaveTextContent('Cambios sin guardar');
  });

  it('al guardar un proveedor nuevo con clave y sin modelos se consultan y se guardan solos', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const list = vi.spyOn(api, 'listProviderModels');
    const { user } = renderPanel(api);
    await user.click(await screen.findByRole('button', { name: 'Añadir proveedor' }));
    const form = screen.getByRole('form', { name: 'Proveedor NewProvider' });
    await user.type(within(form).getByLabelText('BaseUrl'), 'https://new.test/v1');
    await user.click(within(form).getByLabelText('Clave API'));
    await user.paste('${NEW_KEY}');
    await save(user);

    expect(await screen.findByText('Modelos cargados y guardados: «NewProvider» (4).')).toBeInTheDocument();
    expect(list).toHaveBeenCalledExactlyOnceWith(PKG, 'NewProvider');
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    const provider = (await configOf(api)).Providers.NewProvider!;
    expect((provider.Models as { Name: string }[]).map((m) => m.Name)).toContain('z-ai/glm-5.2:free');
    // Guardar otra cosa después no vuelve a preguntar.
    await user.type(within(screen.getByRole('form', { name: 'Proveedor NewProvider' })).getByLabelText('MaxTokens'), '7');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect(list).toHaveBeenCalledTimes(1);
  });

  it('si la consulta automática falla, el guardado vale y se avisa de que los modelos se añaden a mano', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    vi.spyOn(api, 'listProviderModels').mockRejectedValue(new ApiError(502, 'The provider could not be reached (network error).', [], { code: 'models_unreachable' }));
    const { user } = renderPanel(api);
    await user.click(await screen.findByRole('button', { name: 'Añadir proveedor' }));
    const form = screen.getByRole('form', { name: 'Proveedor NewProvider' });
    await user.type(within(form).getByLabelText('BaseUrl'), 'https://new.test/v1');
    await user.click(within(form).getByLabelText('Clave API'));
    await user.paste('${NEW_KEY}');
    await save(user);
    expect(await screen.findByText(/No se pudieron cargar los modelos de «NewProvider»: The provider could not be reached/)).toBeInTheDocument();
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect((await configOf(api)).Providers.NewProvider).toMatchObject({ BaseUrl: 'https://new.test/v1' });
  });
});
