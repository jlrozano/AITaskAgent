// Contraseña maestra en la interfaz (§5.4): candado, diálogo con doble contraseña la primera vez, aviso de claves
// bloqueadas, 423 `secrets_locked` al ejecutar, guardar y validar con la CTA a desbloquear, avisos de guardado y exportar sin claves.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, type ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError, type WorkflowApi } from '../../api/client';
import { createMockApi, type MockApiOptions } from '../../api/mock';
import { AppProviders } from '../../app/providers';
import { usePackages, useRun, useWorkflow } from '../../state';
import { ValidationIndicator } from '../workflows';
import { PackageMenu } from './PackageMenu';
import { PackagePrompts } from './PackagePrompts';
import { SecretsBanner } from './SecretsBanner';
import { SecretsLock } from './SecretsLock';

const FIRST = 'classify-and-route';
const PASSWORD = 'correcta-caballo-bateria';
const locked = { unlocked: false, source: null, hasEncryptedSecrets: true, password: PASSWORD } as const;

function Probe({ open }: { open?: string | null }) {
  const packages = usePackages();
  const { actions, fileName } = useWorkflow();
  const run = useRun();
  useEffect(() => {
    if (open) void packages.open(open);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  return (
    <>
      <span data-testid="file">{fileName ?? ''}</span>
      <span data-testid="dirty">{String(packages.dirty)}</span>
      <span data-testid="run-status">{run.status}</span>
      <span data-testid="run-error">{run.error ?? ''}</span>
      <button type="button" onClick={() => actions.setName('tocado')}>
        ensuciar documento
      </button>
      <button type="button" onClick={() => void run.start({ text: 'hola' })}>
        ejecutar
      </button>
    </>
  );
}

function mount(options: MockApiOptions = {}, open: string | null = FIRST, extra: ReactNode = null, wrap?: (api: WorkflowApi) => WorkflowApi) {
  const real = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
  const api = wrap ? wrap(real) : real;
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <Probe open={open} />
      <SecretsBanner />
      <SecretsLock />
      <PackageMenu />
      <PackagePrompts />
      {extra}
    </AppProviders>,
  );
  return { api: real, user };
}

const button = (name: string | RegExp) => screen.getByRole('button', { name });
const ready = () => waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent(FIRST));
const dialog = () => screen.findByRole('dialog', { name: 'Claves cifradas' });
const passwordField = (dlg: HTMLElement, label: string | RegExp = 'Contraseña maestra') => within(dlg).getByLabelText(label) as HTMLInputElement;

beforeEach(() => {
  window.localStorage.clear();
  window.sessionStorage.clear();
});
afterEach(() => vi.restoreAllMocks());

describe('candado y diálogo de contraseña', () => {
  it('el aviso «Claves bloqueadas · Desbloquear» abre el diálogo; una contraseña incorrecta se descarta y se explica', async () => {
    const { user } = mount({ secrets: locked }, null);
    const banner = await screen.findByRole('region', { name: 'Claves bloqueadas' });
    expect(banner).toHaveTextContent('Claves bloqueadas');
    await user.click(within(banner).getByRole('button', { name: 'Desbloquear' }));
    const dlg = await dialog();
    expect(passwordField(dlg)).toHaveAttribute('type', 'password');
    expect(passwordField(dlg)).toHaveAttribute('autocomplete', 'current-password');
    await user.type(passwordField(dlg), 'equivocada');
    await user.click(within(dlg).getByRole('button', { name: 'Desbloquear' }));
    expect(await within(dlg).findByText(/Contraseña maestra incorrecta/)).toBeInTheDocument();
    // La contraseña no se queda en el campo para el siguiente intento y el servidor sigue bloqueado.
    expect(passwordField(dlg)).toHaveValue('');
    expect(screen.getByRole('button', { name: 'Claves: bloqueadas' })).toBeInTheDocument();
  });

  it('con la correcta se desbloquea: el aviso desaparece y el candado cambia; la contraseña no se guarda en el navegador', async () => {
    const { user } = mount({ secrets: locked }, null);
    await user.click(await screen.findByRole('button', { name: 'Claves: bloqueadas' }));
    const dlg = await dialog();
    await user.type(passwordField(dlg), PASSWORD);
    await user.click(within(dlg).getByRole('button', { name: 'Desbloquear' }));
    expect(await screen.findByRole('button', { name: 'Claves: desbloqueadas' })).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Claves bloqueadas' })).not.toBeInTheDocument();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(screen.getByRole('status')).toHaveTextContent('Claves desbloqueadas');
    // Ni almacenamiento ni DOM guardan la contraseña.
    const stored = [window.localStorage, window.sessionStorage].flatMap((s) => Object.keys(s).map((k) => `${k}=${s.getItem(k)}`)).join('\n');
    expect(stored).not.toContain(PASSWORD);
    expect(document.cookie).not.toContain(PASSWORD);
    expect(document.body.innerHTML).not.toContain(PASSWORD);
  });

  it('la primera vez pide la contraseña dos veces y avisa de que perderla obliga a reintroducir las claves', async () => {
    const { user, api } = mount({ secrets: { unlocked: false, source: null, hasEncryptedSecrets: false, firstTime: true } }, null);
    await user.click(await screen.findByRole('button', { name: 'Claves: sin contraseña' }));
    const dlg = await dialog();
    expect(within(dlg).getByRole('note')).toHaveTextContent(/no se puede recuperar.*volver a introducir todas las claves/);
    expect(passwordField(dlg, 'Contraseña maestra nueva')).toHaveAttribute('autocomplete', 'new-password');
    const submit = within(dlg).getByRole('button', { name: 'Fijar contraseña' });
    expect(submit).toBeDisabled();
    await user.type(passwordField(dlg, 'Contraseña maestra nueva'), 'una-larga');
    await user.type(passwordField(dlg, 'Repite la contraseña'), 'otra-distinta');
    expect(within(dlg).getByText('Las contraseñas no coinciden.')).toBeInTheDocument();
    expect(submit).toBeDisabled();
    await user.clear(passwordField(dlg, 'Repite la contraseña'));
    await user.type(passwordField(dlg, 'Repite la contraseña'), 'una-larga');
    expect(submit).toBeEnabled();
    await user.click(submit);
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(await api.getSecretsStatus()).toMatchObject({ unlocked: true, source: 'session', firstTime: false });
  });

  it('desbloqueado se puede bloquear de nuevo; una contraseña de entorno avisa de que vuelve al reiniciar', async () => {
    const { user, api } = mount({ secrets: { unlocked: true, source: 'environment', hasEncryptedSecrets: true } }, null);
    await user.click(await screen.findByRole('button', { name: 'Claves: desbloqueadas' }));
    const dlg = await dialog();
    expect(dlg).toHaveTextContent('variable de entorno del servidor');
    expect(dlg).toHaveTextContent('hasta que se reinicie el servidor');
    await user.click(within(dlg).getByRole('button', { name: 'Bloquear' }));
    expect(await screen.findByRole('button', { name: 'Claves: bloqueadas' })).toBeInTheDocument();
    expect((await api.getSecretsStatus()).unlocked).toBe(false);
  });

  it('sin claves cifradas no hay aviso aunque no haya contraseña', async () => {
    mount({ secrets: { unlocked: false, source: null, hasEncryptedSecrets: false } }, null);
    expect(await screen.findByRole('button', { name: 'Claves: sin contraseña' })).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Claves bloqueadas' })).not.toBeInTheDocument();
  });
});

describe('423 secrets_locked', () => {
  it('ejecutar con claves bloqueadas pide la contraseña, y al desbloquear la ejecución sigue sola', async () => {
    const { user } = mount({ secrets: locked });
    await ready();
    await user.click(button('ejecutar'));
    const dlg = await dialog();
    expect(dlg).toHaveTextContent('Claves bloqueadas: introduce la contraseña maestra.');
    await user.type(passwordField(dlg), PASSWORD);
    await user.click(within(dlg).getByRole('button', { name: 'Desbloquear' }));
    await waitFor(() => expect(screen.getByTestId('run-status')).toHaveTextContent('completed'));
  });

  it('si se cancela el diálogo, la ejecución falla con el aviso del servidor', async () => {
    const { user } = mount({ secrets: locked });
    await ready();
    await user.click(button('ejecutar'));
    const dlg = await dialog();
    await user.click(within(dlg).getByRole('button', { name: 'Cancelar' }));
    await waitFor(() => expect(screen.getByTestId('run-status')).toHaveTextContent('failed'));
    expect(screen.getByTestId('run-error')).toHaveTextContent('Claves bloqueadas');
  });

  it('guardar el paquete: un 423 abre el diálogo y se repite al desbloquear', async () => {
    let attempts = 0;
    const { user } = mount({ secrets: { unlocked: false, source: null, hasEncryptedSecrets: true, password: PASSWORD } }, FIRST, null, (real) => ({
      ...real,
      savePackage: async (id, request) => {
        attempts += 1;
        if (!(await real.getSecretsStatus()).unlocked) throw new ApiError(423, 'Hace falta la contraseña maestra.', [], { error: 'Hace falta la contraseña maestra.', code: 'secrets_locked' });
        return real.savePackage(id, request);
      },
    }));
    await ready();
    await user.click(button('ensuciar documento'));
    await user.click(button('Guardar'));
    const dlg = await dialog();
    expect(dlg).toHaveTextContent('Hace falta la contraseña maestra.');
    await user.type(passwordField(dlg), PASSWORD);
    await user.click(within(dlg).getByRole('button', { name: 'Desbloquear' }));
    await waitFor(() => expect(screen.getByTestId('dirty')).toHaveTextContent('false'));
    expect(attempts).toBe(2);
    expect(await screen.findByText(/«classify-and-route» guardado/)).toBeInTheDocument();
  });

  it('guardar muestra los avisos del servidor (sin contraseña maestra)', async () => {
    const { user } = mount({ secrets: { unlocked: false, source: null, hasEncryptedSecrets: false } });
    await ready();
    await user.click(button('ensuciar documento'));
    await user.click(button('Guardar'));
    expect(await screen.findByText(/Sin contraseña maestra: las claves se guardaron cifradas solo para este usuario/)).toBeInTheDocument();
  });

  it('validar con claves bloqueadas enseña el error y ofrece desbloquear', async () => {
    const { user } = mount({ secrets: locked }, FIRST, <ValidationIndicator />);
    await ready();
    await user.click(await screen.findByRole('button', { name: 'Validar' }));
    const panel = await screen.findByRole('region', { name: 'Errores de validación' });
    expect(panel).toHaveTextContent('Claves bloqueadas');
    await user.click(within(panel).getByRole('button', { name: 'Desbloquear claves…' }));
    const dlg = await dialog();
    expect(dlg).toHaveTextContent('necesitan las claves cifradas');
    await user.type(passwordField(dlg), PASSWORD);
    await user.click(within(dlg).getByRole('button', { name: 'Desbloquear' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    await user.click(screen.getByRole('button', { name: 'Validar' }));
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Desbloquear claves…' })).not.toBeInTheDocument());
  });
});

describe('exportar sin claves', () => {
  it('enseña la lista de variables que el destinatario debe definir', async () => {
    Object.assign(URL, { createObjectURL: vi.fn(() => 'blob:fake'), revokeObjectURL: vi.fn() });
    const { user } = mount({}, null);
    await screen.findByRole('combobox', { name: 'Paquete' });
    // Un paquete con claves: nuevo desde la configuración «con-claves».
    await user.click(button(/^Más/));
    await user.click(screen.getByRole('menuitem', { name: 'Nuevo desde configuración…' }));
    const dlg = await screen.findByRole('dialog', { name: 'Nuevo paquete desde configuración' });
    await user.type(within(dlg).getByLabelText('Nombre del paquete'), 'con-clave');
    await user.selectOptions(await within(dlg).findByLabelText('Configuración de la biblioteca'), 'con-claves');
    await user.click(within(dlg).getByRole('button', { name: 'Crear' }));
    await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent('con-clave'));
    await user.click(button(/^Más/));
    await user.click(screen.getByRole('menuitem', { name: /Exportar sin claves/ }));
    const variables = await screen.findByRole('dialog', { name: 'Variables que debe definir el destinatario' });
    expect(within(variables).getByText('WD_OPENROUTERBASE_APIKEY')).toBeInTheDocument();
    expect(within(variables).getByText('WD_DOCS_DOCS_TOKEN')).toBeInTheDocument();
  });
});
