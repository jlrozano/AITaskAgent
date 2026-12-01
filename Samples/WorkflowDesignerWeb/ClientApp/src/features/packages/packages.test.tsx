// Menú de paquetes, «sin guardar», conflicto 409, recuperar, confianza, migración y candado, sobre la API simulada.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, type ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createMockApi, type MockApi, type MockApiOptions } from '../../api/mock';
import { mockPackageId } from '../../api/mockPackages';
import { AppProviders } from '../../app/providers';
import { useEnvironment, usePackages, useRun, useWorkflow } from '../../state';
import { MigrationBanner } from './MigrationBanner';
import { PackageMenu } from './PackageMenu';
import { PackagePrompts } from './PackagePrompts';
import { SecretsLock } from './SecretsLock';

const FIRST = 'classify-and-route';

/** Abre un paquete del mock (si se pide) y expone el estado que mira el menú. */
function Probe({ open }: { open?: string | null }) {
  const packages = usePackages();
  const { actions, fileName, document } = useWorkflow();
  const env = useEnvironment();
  const run = useRun();
  useEffect(() => {
    if (open) void packages.open(open);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  return (
    <>
      <span data-testid="file">{fileName ?? ''}</span>
      <span data-testid="dirty">{String(packages.dirty)}</span>
      <span data-testid="readonly">{String(packages.current?.readOnly ?? false)}</span>
      <span data-testid="run-status">{run.status}</span>
      <span data-testid="ids">{document.steps.map((s) => s.id).join(',')}</span>
      <span data-testid="env-loaded">{String(env.environment !== null)}</span>
      <button type="button" onClick={() => actions.setName('tocado')}>
        ensuciar documento
      </button>
      {/* Un 409 es lo que algunos tests provocan a propósito: ya queda anotado como conflicto, no es un rechazo sin atender. */}
      <button type="button" onClick={() => void env.savePrompt('nuevo', 'hola').catch(() => undefined)}>
        escribir prompt
      </button>
      <button type="button" onClick={() => void run.start({ text: 'hola' })}>
        ejecutar
      </button>
    </>
  );
}

function mount(options: MockApiOptions = {}, open: string | null = FIRST, extra: ReactNode = null) {
  const api: MockApi = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <Probe open={open} />
      <PackageMenu />
      <PackagePrompts />
      {extra}
    </AppProviders>,
  );
  return { api, user };
}

const file = () => screen.getByTestId('file');
const ready = (name = FIRST) => waitFor(() => expect(file()).toHaveTextContent(name));
const dirty = () => screen.getByTestId('dirty');
const select = () => screen.getByRole('combobox', { name: 'Paquete' });
const button = (name: string | RegExp) => screen.getByRole('button', { name });
type User = ReturnType<typeof userEvent.setup>;
const more = async (user: User, item: string | RegExp) => {
  await user.click(button(/^Más/));
  await user.click(screen.getByRole('menuitem', { name: item }));
};

beforeEach(() => {
  window.localStorage.clear();
});
afterEach(() => vi.restoreAllMocks());

describe('PackageMenu', () => {
  it('lista los paquetes con su fecha y abre el elegido', async () => {
    const { user } = mount();
    await ready();
    expect(within(select()).getByRole('option', { name: /refine-loop · .*2026/ })).toBeInTheDocument();
    await user.selectOptions(select(), 'refine-loop');
    await ready('refine-loop');
  });

  it('guardar como con un nombre inválido o repetido no deja confirmar', async () => {
    const { user } = mount();
    await ready();
    await user.click(button('Guardar como…'));
    const dialog = screen.getByRole('dialog');
    const input = within(dialog).getByLabelText('Nombre del paquete');
    await user.type(input, 'mal nombre');
    expect(within(dialog).getByRole('alert')).toHaveTextContent('Usa solo letras');
    expect(within(dialog).getByRole('button', { name: 'Guardar' })).toBeDisabled();
    await user.clear(input);
    await user.type(input, 'refine-loop');
    expect(within(dialog).getByRole('alert')).toHaveTextContent('Ya existe');
  });

  it('guardar como crea el paquete con otro id, pasa a editarlo y queda sin cambios', async () => {
    const { api, user } = mount();
    await ready();
    await user.click(button('Guardar como…'));
    await user.type(within(screen.getByRole('dialog')).getByLabelText('Nombre del paquete'), 'otro.v2');
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Guardar' }));
    await ready('otro.v2');
    expect(await within(select()).findByRole('option', { name: /otro\.v2 ·/ })).toBeInTheDocument();
    expect(dirty()).toHaveTextContent('false');
    const copy = (await api.listPackages()).find((p) => p.name === 'otro.v2')!;
    expect(copy.id).not.toBe(mockPackageId(FIRST));
    expect(copy.open).toBe(true);
  });

  it('nuevo crea un paquete vacío en el servidor y lo abre sin cambios pendientes', async () => {
    const { api, user } = mount();
    await ready();
    await user.click(button('Nuevo'));
    await user.type(within(screen.getByRole('dialog')).getByLabelText('Nombre del paquete'), 'mi-flujo');
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Crear' }));
    await ready('mi-flujo');
    expect(screen.getByTestId('ids')).toHaveTextContent(/^$/);
    expect(dirty()).toHaveTextContent('false');
    expect((await api.listPackages()).map((p) => p.name)).toContain('mi-flujo');
  });

  it('con cambios sin guardar pide confirmar antes de abrir otro y, al descartar, cierra el anterior', async () => {
    const { api, user } = mount();
    await ready();
    await user.click(button('ensuciar documento'));
    expect(dirty()).toHaveTextContent('true');
    await user.selectOptions(select(), 'refine-loop');
    const dialog = screen.getByRole('dialog');
    expect(dialog).toHaveTextContent('cambios sin guardar');
    await user.click(within(dialog).getByRole('button', { name: 'Cancelar' }));
    expect(file()).toHaveTextContent(FIRST);

    await user.selectOptions(select(), 'refine-loop');
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Descartar cambios' }));
    await ready('refine-loop');
    const open = (await api.listPackages()).filter((p) => p.open).map((p) => p.name);
    expect(open).toEqual(['refine-loop']);
    expect(dirty()).toHaveTextContent('false');
  });

  it('guardar envía el documento a la copia de trabajo, empaqueta y limpia el «sin guardar»', async () => {
    const { api, user } = mount();
    await ready();
    await user.click(button('ensuciar documento'));
    await user.click(button('Guardar'));
    await waitFor(() => expect(dirty()).toHaveTextContent('false'));
    await api.closePackage(mockPackageId(FIRST), false);
    await api.openPackage(mockPackageId(FIRST));
    expect((await api.getWorkflow(mockPackageId(FIRST))).document.name).toBe('tocado');
  });

  it('un schema, un prompt o la configuración se escriben solos en el zip: no dejan el paquete sin guardar', async () => {
    const { api, user } = mount();
    await ready();
    await waitFor(() => expect(screen.getByTestId('env-loaded')).toHaveTextContent('true'));
    expect(dirty()).toHaveTextContent('false');
    await user.click(button('escribir prompt'));
    await waitFor(async () => expect(await api.listPrompts(mockPackageId(FIRST))).toContain('nuevo'));
    expect(dirty()).toHaveTextContent('false');
    expect(button('Guardar')).not.toHaveTextContent('●');
  });

  it('si el zip cambió por fuera, escribir un prompt queda pendiente (●) y abre el conflicto', async () => {
    const { api, user } = mount();
    await ready();
    await waitFor(() => expect(screen.getByTestId('env-loaded')).toHaveTextContent('true'));
    api.controls.touchSaved(mockPackageId(FIRST));
    await user.click(button('escribir prompt'));
    await waitFor(() => expect(dirty()).toHaveTextContent('true'));
    expect(button('Guardar')).toHaveTextContent('●');
    expect(await screen.findByRole('dialog', { name: /ha cambiado en el disco/ })).toBeInTheDocument();
  });

  it('el título de la pestaña lleva ● con cambios sin guardar', async () => {
    const { AppHeader } = await import('../../app/AppHeader');
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const user = userEvent.setup();
    render(
      <AppProviders api={api}>
        <Probe open={FIRST} />
        <AppHeader route={{ view: 'designer', package: FIRST }} navigate={() => true} />
      </AppProviders>,
    );
    await ready();
    expect(screen.getByLabelText('Paquete abierto')).toHaveTextContent(/^classify-and-route$/);
    await user.click(button('ensuciar documento'));
    expect(screen.getByLabelText('Paquete abierto')).toHaveTextContent('classify-and-route ●');
    expect(document.title).toContain('classify-and-route ●');
  });

  it('renombra el paquete abierto sin perder los cambios sin guardar', async () => {
    const { api, user } = mount();
    await ready();
    await user.click(button('ensuciar documento'));
    await more(user, 'Renombrar…');
    const input = within(screen.getByRole('dialog')).getByLabelText('Nombre del paquete');
    expect(input).toHaveValue(FIRST);
    await user.clear(input);
    await user.type(input, 'clasifica');
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Renombrar' }));
    await ready('clasifica');
    expect(dirty()).toHaveTextContent('true');
    expect((await api.listPackages()).map((p) => p.name)).toContain('clasifica');
  });

  it('cerrar con cambios pregunta; borrar pide confirmación y deja el editor sin paquete', async () => {
    const { api, user } = mount();
    await ready();
    await user.click(button('ensuciar documento'));
    await more(user, 'Cerrar paquete');
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Descartar cambios' }));
    await waitFor(() => expect(file()).toHaveTextContent(/^$/));
    expect((await api.listPackages()).some((p) => p.open)).toBe(false);

    await user.selectOptions(select(), 'refine-loop');
    await ready('refine-loop');
    await more(user, 'Borrar paquete…');
    expect(screen.getByRole('dialog')).toHaveTextContent('¿Borrar «refine-loop»');
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Borrar' }));
    await waitFor(() => expect(file()).toHaveTextContent(/^$/));
    await waitFor(() => expect(within(select()).queryByRole('option', { name: /refine-loop/ })).not.toBeInTheDocument());
  });

  it('importar un .zip pregunta el nombre (propuesto del fichero), lo sube y lo abre', async () => {
    const { api, user } = mount();
    await ready();
    const zip = new File(['zip'], 'Mi flujo (2).zip', { type: 'application/zip' });
    await user.upload(screen.getByLabelText('Elegir un paquete .zip'), zip);
    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByLabelText('Nombre del paquete')).toHaveValue('Mi-flujo-2');
    await user.click(within(dialog).getByRole('button', { name: 'Importar' }));
    await ready('Mi-flujo-2');
    expect((await api.listPackages()).map((p) => p.name)).toContain('Mi-flujo-2');
  });

  it('un zip que el servidor rechaza (422) muestra el motivo y no cambia de paquete', async () => {
    const { user } = mount();
    await ready();
    await user.upload(screen.getByLabelText('Elegir un paquete .zip'), new File([], 'vacio.zip'));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Importar' }));
    expect(await screen.findByText(/no es un zip válido/)).toBeInTheDocument();
    expect(file()).toHaveTextContent(FIRST);
  });

  it('exportar descarga el zip guardado; sin claves lista las variables que habrá que definir', async () => {
    const createUrl = vi.fn(() => 'blob:fake');
    Object.assign(URL, { createObjectURL: createUrl, revokeObjectURL: vi.fn() });
    const { user } = mount();
    await ready();
    await more(user, 'Exportar paquete (.zip)');
    await waitFor(() => expect(createUrl).toHaveBeenCalledTimes(1));
    await more(user, /Exportar sin claves/);
    // El paquete de ejemplo trae un servidor MCP con un token cifrado: el destinatario tendrá que aportarlo.
    const variables = await screen.findByRole('dialog', { name: 'Variables que debe definir el destinatario' });
    expect(within(variables).getByText('WD_DOCS_DOCS_TOKEN')).toBeInTheDocument();
    await user.click(within(variables).getByRole('button', { name: 'Entendido' }));
    await more(user, 'Exportar YAML');
    await waitFor(() => expect(createUrl).toHaveBeenCalledTimes(3));
  });

  it('avisa al cerrar o recargar la pestaña solo con cambios sin guardar', async () => {
    const { user } = mount();
    await ready();
    const unload = () => {
      const event = new Event('beforeunload', { cancelable: true });
      window.dispatchEvent(event);
      return event.defaultPrevented;
    };
    expect(unload()).toBe(false);
    await user.click(button('ensuciar documento'));
    expect(unload()).toBe(true);
    await user.click(button('Guardar'));
    await waitFor(() => expect(dirty()).toHaveTextContent('false'));
    expect(unload()).toBe(false);
  });

  it('un paquete con id duplicado lo dice en la lista y ofrece asignarle un id nuevo antes de abrirlo', async () => {
    const { api, user } = mount({ duplicateIds: ['refine-loop'] }, null);
    const option = await screen.findByRole('option', { name: /refine-loop · .*id duplicado/ });
    expect(option).toBeEnabled();
    const before = (await api.listPackages()).find((p) => p.name === 'refine-loop')!.id;
    await user.selectOptions(select(), option);
    const dialog = screen.getByRole('dialog', { name: 'Id duplicado' });
    expect(file()).toHaveTextContent(/^$/);
    api.controls.setDuplicateIds([]);
    await user.click(within(dialog).getByRole('button', { name: 'Asignar un id nuevo' }));
    await ready('refine-loop');
    expect((await api.listPackages()).find((p) => p.name === 'refine-loop')!.id).not.toBe(before);
  });

  it('un paquete en solo lectura lo indica y no deja guardar ni renombrar', async () => {
    const { user } = mount({ locked: [FIRST] });
    await ready();
    expect(await screen.findByText('Solo lectura')).toBeInTheDocument();
    expect(button('Guardar')).toBeDisabled();
    await user.click(button(/^Más/));
    expect(screen.getByRole('menuitem', { name: 'Renombrar…' })).toBeDisabled();
  });
});

describe('sesión de edición viva en el servidor', () => {
  it('al recargar la página con la copia de trabajo ya cambiada, el paquete aparece sin guardar', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const id = mockPackageId(FIRST);
    await api.openPackage(id);
    api.controls.touchSaved(id);
    await api.savePrompt(id, 'huerfano', 'x').catch(() => undefined); // 409: queda solo en la copia de trabajo
    render(
      <AppProviders api={api}>
        <Probe open={FIRST} />
      </AppProviders>,
    );
    await ready();
    expect(dirty()).toHaveTextContent('true');
  });
});

describe('conflicto de guardado (409)', () => {
  async function conflict() {
    const view = mount();
    await ready();
    await view.user.click(button('ensuciar documento'));
    view.api.controls.touchSaved(mockPackageId(FIRST));
    await view.user.click(button('Guardar'));
    const dialog = await screen.findByRole('dialog', { name: /ha cambiado en el disco/ });
    return { ...view, dialog };
  }

  it('ofrece sobrescribir, guardar como y recargar; sobrescribir guarda con force', async () => {
    const { api, user, dialog } = await conflict();
    expect(within(dialog).getByRole('alert')).toHaveTextContent('modificado fuera del diseñador');
    for (const name of ['Cancelar', 'Recargar (descartar mis cambios)', 'Guardar como…', 'Sobrescribir']) expect(within(dialog).getByRole('button', { name })).toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: 'Sobrescribir' }));
    await waitFor(() => expect(dirty()).toHaveTextContent('false'));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    await api.closePackage(mockPackageId(FIRST), false);
    await api.openPackage(mockPackageId(FIRST));
    expect((await api.getWorkflow(mockPackageId(FIRST))).document.name).toBe('tocado');
  });

  it('guardar como desde el conflicto conserva ambos', async () => {
    const { api, user, dialog } = await conflict();
    await user.click(within(dialog).getByRole('button', { name: 'Guardar como…' }));
    await user.type(within(screen.getByRole('dialog')).getByLabelText('Nombre del paquete'), 'mi-version');
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Guardar' }));
    await ready('mi-version');
    expect(dirty()).toHaveTextContent('false');
    expect((await api.listPackages()).map((p) => p.name)).toEqual(expect.arrayContaining([FIRST, 'mi-version']));
  });

  it('recargar descarta lo propio y vuelve a abrir el zip', async () => {
    const { user, dialog } = await conflict();
    await user.click(within(dialog).getByRole('button', { name: 'Recargar (descartar mis cambios)' }));
    await waitFor(() => expect(dirty()).toHaveTextContent('false'));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(file()).toHaveTextContent(FIRST);
  });

  it('cancelar deja el paquete tal cual, con sus cambios', async () => {
    const { user, dialog } = await conflict();
    await user.click(within(dialog).getByRole('button', { name: 'Cancelar' }));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(dirty()).toHaveTextContent('true');
  });
});

describe('copia de trabajo huérfana', () => {
  it('ofrece recuperar o descartar; recuperar abre la copia y deja el paquete sin guardar', async () => {
    const { user } = mount({ recoverable: [FIRST] }, null);
    await screen.findByRole('combobox', { name: 'Paquete' });
    await user.selectOptions(select(), FIRST);
    const dialog = await screen.findByRole('dialog', { name: /sesión anterior/ });
    await user.click(within(dialog).getByRole('button', { name: 'Recuperar los cambios' }));
    await ready();
    expect(dirty()).toHaveTextContent('true');
  });

  it('descartar abre el zip tal como está y cancelar no abre nada', async () => {
    const { user } = mount({ recoverable: [FIRST] }, null);
    await screen.findByRole('combobox', { name: 'Paquete' });
    await user.selectOptions(select(), FIRST);
    await user.click(within(await screen.findByRole('dialog', { name: /sesión anterior/ })).getByRole('button', { name: 'Cancelar' }));
    expect(file()).toHaveTextContent(/^$/);

    await user.selectOptions(select(), FIRST);
    await user.click(within(await screen.findByRole('dialog', { name: /sesión anterior/ })).getByRole('button', { name: 'Descartar los cambios' }));
    await ready();
    expect(dirty()).toHaveTextContent('false');
  });
});

describe('confianza en un paquete ajeno', () => {
  it('antes de la primera ejecución muestra qué puede hacer y, al confiar, ejecuta', async () => {
    const { api, user } = mount({ untrusted: [FIRST] });
    await ready();
    await waitFor(() => expect(screen.getByTestId('env-loaded')).toHaveTextContent('true'));
    await user.click(button('ejecutar'));
    const dialog = await screen.findByRole('dialog', { name: /¿Confiar en «classify-and-route»\?/ });
    expect(within(dialog).getByText('docs')).toBeInTheDocument();
    expect(within(dialog).getByText('npx -y @example/docs-mcp')).toBeInTheDocument();
    expect(within(dialog).getByText('${HOME}/docs')).toBeInTheDocument();
    expect(screen.getByTestId('run-status')).toHaveTextContent('idle');

    await user.click(within(dialog).getByRole('button', { name: 'Confiar y ejecutar' }));
    await waitFor(() => expect(screen.getByTestId('run-status')).toHaveTextContent('completed'));
    await expect(api.startRun({ package: mockPackageId(FIRST), input: {} })).resolves.toBeDefined();
  });

  it('cancelar no ejecuta nada y se vuelve a preguntar la próxima vez', async () => {
    const { user } = mount({ untrusted: [FIRST] });
    await ready();
    await user.click(button('ejecutar'));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Cancelar' }));
    expect(screen.getByTestId('run-status')).toHaveTextContent('idle');
    await user.click(button('ejecutar'));
    expect(await screen.findByRole('dialog', { name: /¿Confiar en/ })).toBeInTheDocument();
  });

  it('un paquete de confianza se ejecuta sin preguntar', async () => {
    const { user } = mount();
    await ready();
    await user.click(button('ejecutar'));
    await waitFor(() => expect(screen.getByTestId('run-status')).toHaveTextContent('completed'));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('si el servidor responde 403 untrusted aunque la UI crea que sí, pregunta y reintenta', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const user = userEvent.setup();
    render(
      <AppProviders api={api}>
        <Probe open={FIRST} />
        <PackagePrompts />
      </AppProviders>,
    );
    await ready();
    api.controls.setUntrusted(mockPackageId(FIRST), true);
    await user.click(button('ejecutar'));
    await user.click(within(await screen.findByRole('dialog', { name: /¿Confiar en/ })).getByRole('button', { name: 'Confiar y ejecutar' }));
    await waitFor(() => expect(screen.getByTestId('run-status')).toHaveTextContent('completed'));
  });
});

describe('migración del workspace antiguo', () => {
  it('con formato antiguo ofrece migrar: revisa, migra y enseña el informe', async () => {
    const { api, user } = mount({ legacyWorkspace: true }, null, <MigrationBanner />);
    const banner = await screen.findByText(/formato antiguo/);
    expect(banner).toBeInTheDocument();
    await user.click(button('Revisar y migrar…'));
    const dialog = screen.getByRole('dialog', { name: 'Migrar el workspace a paquetes' });
    expect(dialog).toHaveTextContent('workflow-antiguo');
    expect(dialog).toHaveTextContent('legacy/');
    await user.click(within(dialog).getByRole('button', { name: 'Migrar ahora' }));
    const done = await screen.findByRole('dialog', { name: 'Migración terminada' });
    expect(done).toHaveTextContent('workflow-antiguo');
    await user.click(within(done).getByText('Cerrar'));
    expect(screen.queryByText(/formato antiguo/)).not.toBeInTheDocument();
    expect((await api.listPackages()).map((p) => p.name)).toContain('workflow-antiguo');
  });

  it('sin formato antiguo no pinta nada y «Ahora no» oculta el aviso', async () => {
    const quiet = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const { unmount } = render(
      <AppProviders api={quiet}>
        <MigrationBanner />
      </AppProviders>,
    );
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(screen.queryByText(/formato antiguo/)).not.toBeInTheDocument();
    unmount();

    const { user } = mount({ legacyWorkspace: true }, null, <MigrationBanner />);
    await screen.findByText(/formato antiguo/);
    await user.click(button('Ahora no'));
    expect(screen.queryByText(/formato antiguo/)).not.toBeInTheDocument();
  });
});

describe('candado de claves', () => {
  it('muestra el estado de GET /secrets/status y avisa si hay claves cifradas bloqueadas', async () => {
    const { user } = mount({ secrets: { unlocked: false, source: null, hasEncryptedSecrets: true } }, null, <SecretsLock />);
    const lock = await screen.findByRole('button', { name: 'Claves: bloqueadas' });
    await user.click(lock);
    const dialog = screen.getByRole('dialog', { name: 'Claves cifradas' });
    expect(dialog).toHaveTextContent('Bloqueadas');
    expect(within(dialog).getByRole('alert')).toHaveTextContent('no tiene la contraseña maestra');
  });

  it('desbloqueado dice de dónde sale la contraseña; sin la ruta en el servidor no se pinta', async () => {
    const { user } = mount({ secrets: { unlocked: true, source: 'environment', hasEncryptedSecrets: true } }, null, <SecretsLock />);
    await user.click(await screen.findByRole('button', { name: 'Claves: desbloqueadas' }));
    expect(screen.getByRole('dialog')).toHaveTextContent('variable de entorno del servidor');
  });

  it('sin endpoint (servidor anterior a P2) no hay candado', async () => {
    const real = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const api = { ...real, getSecretsStatus: () => Promise.reject(new Error('404')) };
    render(
      <AppProviders api={api}>
        <SecretsLock />
      </AppProviders>,
    );
    await new Promise((r) => setTimeout(r, 20));
    expect(screen.queryByRole('button', { name: /Claves/ })).not.toBeInTheDocument();
  });
});
