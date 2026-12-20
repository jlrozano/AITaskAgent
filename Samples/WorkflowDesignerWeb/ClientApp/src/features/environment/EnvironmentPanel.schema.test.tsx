// Proveedores, perfiles y valores por defecto dirigidos por el JSON Schema de cada tipo de servicio, y los selectores de modelo.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import type { WorkflowApi } from '../../api/client';
import { createMockApi } from '../../api/mock';
import { mockPackageId } from '../../api/mockPackages';
import type { EnvironmentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { OpenPackage } from '../../test/OpenPackage';
import { EnvironmentPanel } from './EnvironmentPanel';

const PKG = mockPackageId('classify-and-route');

/** Configuración de partida: un proveedor de cada tipo que importa y un perfil sobre claude-code. */
function baseConfig(): EnvironmentDto {
  return {
    DefaultProfile: 'R1',
    Providers: {
      Claude: {
        ServiceType: 'claude-code',
        Inference: { MaxTokens: 100, Temperature: 0.5, Options: { Tools: ['Read'], Legacy: 'x', MaxTurns: 3 }, Custom: 1 },
        Models: [{ Name: 'sonnet' }],
      },
      Gem: { ServiceType: 'gemini', ApiKey: '${GEM_KEY}', Models: [{ Name: 'gemini-2.5-flash' }] },
      OA: { ServiceType: 'openai', BaseUrl: 'https://oa.test/v1', ApiKey: '${OA_KEY}', Inference: { Options: { Unknown: 7 } } },
      Router: { ServiceType: 'openrouter', BaseUrl: 'https://or.test/v1', ApiKey: '${OR_KEY}' },
    },
    Profiles: {
      R1: { Provider: 'Claude', Model: 'sonnet', Inference: { Options: { MaxTurns: 3 } } },
    },
  };
}

async function apiWith(change: (config: EnvironmentDto) => void = () => undefined): Promise<WorkflowApi> {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  await api.openPackage(PKG);
  const config = baseConfig();
  change(config);
  await api.saveConfig(PKG, config);
  return api;
}

function renderPanel(api: WorkflowApi) {
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <OpenPackage name="classify-and-route" />
      <EnvironmentPanel />
    </AppProviders>,
  );
  return { api, user };
}

type User = ReturnType<typeof userEvent.setup>;
const status = () => screen.getByRole('status', { name: 'Estado del entorno' });
const save = (user: User) => user.click(screen.getByRole('button', { name: 'Guardar' }));
const saved = async (api: WorkflowApi) => (await api.getConfig(PKG)) as EnvironmentDto;
const pick = async (user: User, list: 'Proveedores' | 'Perfiles', name: string) =>
  user.click(within(await screen.findByRole('list', { name: list })).getByRole('button', { name }));
const providerForm = (name: string) => screen.findByRole('form', { name: `Proveedor ${name}` });
const roleForm = (name: string) => screen.findByRole('form', { name: `Perfil ${name}` });
const openProfiles = async (user: User) => user.click(await screen.findByRole('tab', { name: 'Perfiles' }));
const inference = (config: EnvironmentDto, provider: string) => (config.Providers[provider]!.Inference ?? {}) as Record<string, unknown>;

describe('proveedor dirigido por el esquema', () => {
  it('claude-code no pide BaseUrl, no tiene clave ni temperatura, y lo que no aplica se conserva sin mostrarse', async () => {
    const { api, user } = renderPanel(await apiWith());
    const form = await providerForm('Claude');
    // BaseUrl existe pero es opcional con valor por defecto; ni error ni asterisco.
    const baseUrl = within(form).getByLabelText('BaseUrl');
    expect(baseUrl).toHaveAttribute('placeholder', 'claude');
    expect(within(form).queryByRole('alert')).not.toBeInTheDocument();
    expect(within(form).queryByLabelText(/Clave API/)).not.toBeInTheDocument();
    expect(within(form).queryByLabelText('ApiVersion')).not.toBeInTheDocument();
    expect(within(form).queryByLabelText('Temperature')).not.toBeInTheDocument();
    expect(within(form).queryByLabelText('TopP')).not.toBeInTheDocument();
    // Opciones propias como campos con su tipo.
    expect(within(form).getByLabelText('MaxTurns')).toHaveValue(3);
    expect(within(form).getByLabelText('MaxConcurrentRequests')).toBeInTheDocument();
    const toolMode = within(form).getByLabelText('ToolMode');
    expect(within(toolMode).getAllByRole('option').map((o) => o.textContent)).toEqual(['(por defecto)', 'native', 'tags']);
    // additionalProperties: false → no hay editor libre de opciones.
    expect(within(form).queryByText('Opciones', { selector: 'legend' })).not.toBeInTheDocument();
    expect(within(form).queryByText('Otras opciones', { selector: 'legend' })).not.toBeInTheDocument();
    expect(within(form).getByText(/Se conservan sin mostrar.*Temperature.*Legacy.*Custom/)).toBeInTheDocument();

    await user.clear(within(form).getByLabelText('MaxTurns'));
    await user.type(within(form).getByLabelText('MaxTurns'), '5');
    await user.selectOptions(toolMode, 'tags');
    await user.click(within(form).getByRole('button', { name: 'Añadir a «Tools»' }));
    await user.type(within(form).getByLabelText('Tools 2'), 'Edit');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    // Cada valor va a su x-path; lo que el formulario no muestra queda intacto.
    expect(inference(await saved(api), 'Claude')).toEqual({
      MaxTokens: 100,
      Temperature: 0.5,
      Custom: 1,
      Options: { Tools: ['Read', 'Edit'], Legacy: 'x', MaxTurns: 5, ToolMode: 'tags' },
    });
    expect((await saved(api)).Providers.Claude).not.toHaveProperty('ApiKey');
    expect((await saved(api)).Providers.Claude).not.toHaveProperty('BaseUrl');
  });

  it('openrouter exige BaseUrl y azure-openai también ApiVersion; lo con valor por defecto no se exige', async () => {
    const { user } = renderPanel(await apiWith());
    await pick(user, 'Proveedores', 'Router');
    const router = await providerForm('Router');
    await user.clear(within(router).getByLabelText('BaseUrl *'));
    expect(within(router).getByRole('alert')).toHaveTextContent('Falta la BaseUrl');

    await user.selectOptions(within(router).getByLabelText('ServiceType'), 'azure-openai');
    await user.type(within(router).getByLabelText('BaseUrl *'), 'https://az.test');
    expect(within(router).getByRole('alert')).toHaveTextContent('Falta ApiVersion: el servicio «azure-openai» lo exige.');
    await user.type(within(router).getByLabelText('ApiVersion *'), '2024-06-01');
    expect(within(router).queryByRole('alert')).not.toBeInTheDocument();
  });

  it('escribe cada valor donde dice su x-path (tipado u opción), conserva lo desconocido y ofrece opciones libres solo si el esquema las admite', async () => {
    const { api, user } = renderPanel(await apiWith());
    await pick(user, 'Proveedores', 'OA');
    const form = await providerForm('OA');
    await user.type(within(form).getByLabelText('Temperature'), '0.4');
    await user.type(within(form).getByLabelText('RetryMaxAttempts'), '3');
    await user.click(within(form).getByLabelText('UseStreaming'));
    await user.selectOptions(within(form).getByLabelText('UseStreaming'), 'true');
    await user.click(within(form).getByRole('button', { name: 'Añadir a «Otras opciones»' }));
    await user.type(within(form).getByLabelText('Otras opciones: nombre 2'), 'Foo');
    await user.type(within(form).getByLabelText('Otras opciones: valor 2'), 'bar');
    // La opción que ya traía el fichero y el esquema no declara está en el editor libre, no se pierde.
    expect(within(form).getByLabelText('Otras opciones: nombre 1')).toHaveValue('Unknown');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect(inference(await saved(api), 'OA')).toEqual({ Temperature: 0.4, UseStreaming: true, Options: { Unknown: 7, RetryMaxAttempts: 3, Foo: 'bar' } });

    // gemini cierra el esquema: sus opciones propias sí, el editor libre no.
    await pick(user, 'Proveedores', 'Gem');
    const gem = await providerForm('Gem');
    expect(within(gem).getByLabelText('TopK')).toBeInTheDocument();
    expect(within(gem).getByLabelText('ThinkingBudget')).toBeInTheDocument();
    expect(within(gem).queryByRole('button', { name: /Añadir a «(Otras )?[oO]pciones»/ })).not.toBeInTheDocument();
  });

  it('un valor vacío no se escribe y vaciar un campo lo quita', async () => {
    const { api, user } = renderPanel(await apiWith());
    await pick(user, 'Proveedores', 'Gem');
    const form = await providerForm('Gem');
    await user.type(within(form).getByLabelText('TopK'), '40');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect(inference(await saved(api), 'Gem')).toEqual({ Options: { TopK: 40 } });
    await user.clear(within(form).getByLabelText('TopK'));
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect(await saved(api)).toMatchObject({ Providers: { Gem: { ServiceType: 'gemini' } } });
    expect((await saved(api)).Providers.Gem).not.toHaveProperty('Inference');
  });

  it('sin esquema en el catálogo (servidor antiguo) vuelven los campos de siempre', async () => {
    const real = await apiWith();
    const api: WorkflowApi = {
      ...real,
      getCatalog: async () => {
        const catalog = await real.getCatalog();
        return { ...catalog, llm: { serviceTypes: (catalog.llm?.serviceTypes ?? []).map(({ name, listsModels }) => ({ name, listsModels })) } };
      },
    };
    renderPanel(api);
    const form = await providerForm('Claude');
    // Sin esquema Claude vuelve a exigir BaseUrl (como siempre) y muestra los campos fijos.
    expect(await within(form).findByLabelText('Temperatura')).toBeInTheDocument();
    expect(within(form).getByLabelText('ApiVersion')).toBeInTheDocument();
    expect(within(form).getByLabelText('Clave API')).toBeInTheDocument();
    expect(within(form).getByLabelText('BaseUrl *')).toBeInTheDocument();
  });
});

describe('perfil dirigido por el esquema de su proveedor', () => {
  it('muestra las propiedades de ámbito perfil del servicio del proveedor y, al cambiar de proveedor, cambian; lo que no aplica se conserva', async () => {
    const { api, user } = renderPanel(await apiWith());
    await openProfiles(user);
    const form = await roleForm('R1');
    expect(within(form).getByLabelText('MaxTurns')).toHaveValue(3);
    expect(within(form).getByLabelText('SessionMode')).toBeInTheDocument();
    // MaxConcurrentRequests es solo de proveedor; Temperature no existe en claude-code.
    expect(within(form).queryByLabelText('MaxConcurrentRequests')).not.toBeInTheDocument();
    expect(within(form).queryByLabelText('Temperature')).not.toBeInTheDocument();
    expect(within(form).getByText(/Precedencia: proveedor < «Por defecto \(todos los perfiles\)» < perfil/)).toBeInTheDocument();

    await user.selectOptions(within(form).getByLabelText('Proveedor'), 'Gem');
    expect(within(form).getByLabelText('Temperature')).toBeInTheDocument();
    expect(within(form).getByLabelText('TopK')).toBeInTheDocument();
    expect(within(form).queryByLabelText('MaxTurns')).not.toBeInTheDocument();
    expect(within(form).getByText(/Se conservan sin mostrar, porque no aplican a este proveedor: MaxTurns\./)).toBeInTheDocument();
    await user.type(within(form).getByLabelText('TopK'), '20');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    const profile = (await saved(api)).Profiles.R1!;
    expect(profile.Provider).toBe('Gem');
    expect(profile.Inference).toEqual({ Options: { MaxTurns: 3, TopK: 20 } });
  });
});

describe('entrada «Por defecto (todos los perfiles)»', () => {
  const defaultsButton = async () => within(await screen.findByRole('list', { name: 'Perfiles' })).getAllByRole('button')[0]!;

  it('es la primera de la lista, no es un perfil y su formulario no tiene proveedor ni modelo', async () => {
    const { user } = renderPanel(await apiWith());
    await openProfiles(user);
    const first = await defaultsButton();
    expect(first).toHaveTextContent('Por defecto (todos los perfiles)');
    await user.click(first);
    const form = await screen.findByRole('form', { name: 'Valores por defecto de los perfiles' });
    expect(within(form).queryByLabelText('Proveedor')).not.toBeInTheDocument();
    expect(within(form).queryByLabelText('Modelo')).not.toBeInTheDocument();
    expect(within(form).queryByRole('button', { name: 'Borrar perfil' })).not.toBeInTheDocument();
    expect(within(form).getByText(/solo se aplica a los perfiles cuyo proveedor lo admite/)).toBeInTheDocument();
    expect(within(form).getByText(/Precedencia: proveedor < por defecto < perfil/)).toBeInTheDocument();
    expect(within(form).getByText(/gana el del perfil/)).toBeInTheDocument();
    // Unión de lo de ámbito perfil de claude-code, gemini, openai y openrouter; lo solo de proveedor no sale.
    for (const label of ['Temperature', 'TopK', 'ThinkingBudget', 'MaxTurns', 'ToolMode', 'RetryMaxAttempts']) expect(within(form).getByLabelText(label)).toBeInTheDocument();
    expect(within(form).queryByLabelText('MaxConcurrentRequests')).not.toBeInTheDocument();
  });

  it('edita ProfileDefaults.Inference y sin valores no aparece en la configuración guardada', async () => {
    const { api, user } = renderPanel(await apiWith());
    await openProfiles(user);
    await user.click(await defaultsButton());
    const form = await screen.findByRole('form', { name: 'Valores por defecto de los perfiles' });
    await user.type(within(form).getByLabelText('Temperature'), '0.3');
    await user.type(within(form).getByLabelText('TopK'), '10');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect((await saved(api)).ProfileDefaults).toEqual({ Inference: { Temperature: 0.3, Options: { TopK: 10 } } });

    await user.clear(within(form).getByLabelText('Temperature'));
    await user.clear(within(form).getByLabelText('TopK'));
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect(await saved(api)).not.toHaveProperty('ProfileDefaults');
  });

  it('un ProfileDefaults que trae el fichero sobrevive a editar otra cosa, con sus claves desconocidas', async () => {
    const original = { Inference: { MaxTokens: 50, Options: { X: 1 } }, Other: true };
    const { api, user } = renderPanel(await apiWith((c) => ((c as unknown as Record<string, unknown>).ProfileDefaults = original)));
    await pick(user, 'Proveedores', 'Gem');
    await user.type(within(await providerForm('Gem')).getByLabelText('TopK'), '1');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect((await saved(api)).ProfileDefaults).toEqual(original);
  });
});

describe('selectores de modelo', () => {
  it('en la lista de modelos de un proveedor se añade eligiendo del listado y se copian los precios', async () => {
    const { api, user } = renderPanel(await apiWith());
    await pick(user, 'Proveedores', 'Router');
    const form = await providerForm('Router');
    await user.click(within(form).getByRole('button', { name: 'Consultar modelos' }));
    const picker = await within(form).findByRole('combobox', { name: 'Añadir desde el listado del proveedor' });
    expect(within(form).getByText(/4 modelos \(consultados ahora al proveedor\)/)).toBeInTheDocument();
    await user.click(picker);
    // El listado enseña contexto y precios.
    expect(await screen.findByRole('option', { name: /mistralai\/mistral-small-3\.2 · 128k ctx · \$0\.1 \/ \$0\.3/ })).toBeInTheDocument();
    await user.type(picker, 'mistral');
    await user.keyboard('{Enter}');
    expect(within(form).getByLabelText('Nombre del modelo 1')).toHaveValue('mistralai/mistral-small-3.2');
    expect(within(form).getByLabelText('Entrada 1')).toHaveValue(0.1);
    expect(within(form).getByLabelText('Salida 1')).toHaveValue(0.3);
    expect(within(form).getByLabelText('Entrada en caché 1')).toHaveValue(0.05);
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect((await saved(api)).Providers.Router!.Models).toEqual([
      { Name: 'mistralai/mistral-small-3.2', InputPricePerMillion: 0.1, OutputPricePerMillion: 0.3, CachedInputPricePerMillion: 0.05 },
    ]);
  });

  it('«Añadir modelo» en blanco solo si el servicio admite modelos propios o no sabe listar', async () => {
    const { user } = renderPanel(await apiWith());
    // claude-code (allowsCustomModel) y openai sí; gemini (lista y es estricto) no.
    expect(within(await providerForm('Claude')).getByRole('button', { name: 'Añadir modelo' })).toBeInTheDocument();
    await pick(user, 'Proveedores', 'Gem');
    expect(within(await providerForm('Gem')).queryByRole('button', { name: 'Añadir modelo' })).not.toBeInTheDocument();
    await user.selectOptions(within(await providerForm('Gem')).getByLabelText('ServiceType'), 'azure-openai');
    expect(within(await providerForm('Gem')).getByRole('button', { name: 'Añadir modelo' })).toBeInTheDocument();
  });

  it('«Actualizar modelos» dice de dónde sale la lista, también si es fija del servicio (builtin)', async () => {
    const { user } = renderPanel(await apiWith());
    const form = await providerForm('Claude');
    await user.click(within(form).getByRole('button', { name: 'Actualizar modelos' }));
    expect((await within(form).findAllByText(/lista fija del servicio: no se preguntó a nadie/)).length).toBeGreaterThan(0);
    expect(within(form).getByLabelText('Nombre del modelo 1')).toHaveValue('haiku');
  });

  it('el modelo de un perfil: servicio con modelos propios acepta escribir uno y lo declara en el proveedor', async () => {
    const { api, user } = renderPanel(await apiWith());
    await openProfiles(user);
    const form = await roleForm('R1');
    const model = within(form).getByRole('combobox', { name: 'Modelo' });
    await user.click(model);
    await user.type(model, 'mi-modelo-propio');
    await user.click(await screen.findByRole('option', { name: 'Usar «mi-modelo-propio»' }));
    expect(model).toHaveValue('mi-modelo-propio');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    const config = await saved(api);
    expect(config.Profiles.R1!.Model).toBe('mi-modelo-propio');
    expect((config.Providers.Claude!.Models as { Name: string }[]).map((m) => m.Name)).toEqual(['sonnet', 'mi-modelo-propio']);
  });

  it('el modelo de un perfil: servicio estricto solo elige de la lista y «Consultar modelos» añade el listado con sus precios al declararlo', async () => {
    const { api, user } = renderPanel(await apiWith());
    await openProfiles(user);
    const form = await roleForm('R1');
    await user.selectOptions(within(form).getByLabelText('Proveedor'), 'Gem');
    const model = within(form).getByRole('combobox', { name: 'Modelo' });
    expect(model).toHaveValue('gemini-2.5-flash');
    await user.click(model);
    await user.type(model, 'cualquiera');
    // Estricto: no hay «Usar …».
    expect(screen.queryByRole('option', { name: /Usar/ })).not.toBeInTheDocument();
    await user.keyboard('{Escape}');

    // Guardar primero: la consulta usa la configuración guardada.
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    await user.click(within(form).getByRole('button', { name: 'Consultar modelos' }));
    await waitFor(() => expect(within(form).getByText(/3 modelos|2 modelos/)).toBeInTheDocument());
    await user.click(model);
    await user.click(await screen.findByRole('option', { name: /gemini-2\.5-pro/ }));
    expect(model).toHaveValue('gemini-2.5-pro');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    const config = await saved(api);
    expect(config.Profiles.R1!.Model).toBe('gemini-2.5-pro');
    expect((config.Providers.Gem!.Models as { Name: string }[]).map((m) => m.Name)).toEqual(['gemini-2.5-flash', 'gemini-2.5-pro']);
  });

  it('un modelo actual que no está en la lista se sigue viendo, se avisa y no se pierde', async () => {
    const { api, user } = renderPanel(await apiWith((c) => (c.Profiles.R1!.Model = 'modelo-fuera')));
    await openProfiles(user);
    const form = await roleForm('R1');
    expect(within(form).getByRole('combobox', { name: 'Modelo' })).toHaveValue('modelo-fuera');
    expect(within(form).getByText(/«modelo-fuera» no está en la lista de modelos de «Claude»/)).toBeInTheDocument();
    expect(status()).toHaveTextContent('Guardado');
    expect((await saved(api)).Profiles.R1!.Model).toBe('modelo-fuera');
  });

  it('«Consultar modelos» está desactivado con cambios sin guardar', async () => {
    const { user } = renderPanel(await apiWith());
    await openProfiles(user);
    const form = await roleForm('R1');
    await user.type(within(form).getByLabelText('MaxTokens'), '9');
    expect(within(form).getByRole('button', { name: 'Consultar modelos' })).toBeDisabled();
  });
});
