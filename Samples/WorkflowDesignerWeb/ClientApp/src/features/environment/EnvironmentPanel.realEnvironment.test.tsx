// Regresión con la forma REAL del backend: la configuración de `advanced-story` en las fuentes del workspace de ejemplo del repo
// (`workspace-src/advanced-story/config.json`: 3 proveedores sin `Models`, 8 perfiles, `FallbackProviders`, `Storage`, `FileTools`, `Mcp`,
// claves `${VAR}`). Se lee tal cual; las claves no se imprimen. Ya no existe un `environment.json` suelto en el workspace.
import { existsSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { createMockApi } from '../../api/mock';
import type { EnvironmentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { OpenPackage } from '../../test/OpenPackage';
import { EnvironmentPanel } from './EnvironmentPanel';

const file = resolve(__dirname, '../../../../workspace-src/advanced-story/config.json');

describe.skipIf(!existsSync(file))('EnvironmentPanel con la configuración real de advanced-story del repo', () => {
  it('pinta todas las pestañas, proveedores y perfiles sin lanzar', async () => {
    const real = JSON.parse(readFileSync(file, 'utf8')) as EnvironmentDto;
    const api = { ...createMockApi({ latencyMs: 0, eventDelayMs: 0 }), getConfig: async () => real };
    const errors = vi.spyOn(console, 'error').mockImplementation(() => undefined);
    const user = userEvent.setup();
    render(
      <AppProviders api={api}>
        <OpenPackage name="classify-and-route" />
        <EnvironmentPanel />
      </AppProviders>,
    );
    const providers = Object.keys(real.Providers);
    const profiles = Object.keys(real.Profiles);
    expect(providers.length).toBeGreaterThan(0);
    const providerList = await screen.findByRole('list', { name: 'Proveedores' });
    for (const name of providers) {
      await user.click(within(providerList).getByRole('button', { name }));
      expect(screen.getByRole('form', { name: `Proveedor ${name}` })).toBeInTheDocument();
    }
    await user.click(screen.getByRole('tab', { name: 'Perfiles' }));
    const roleList = await screen.findByRole('list', { name: 'Perfiles' });
    for (const name of profiles) {
      await user.click(within(roleList).getByRole('button', { name }));
      expect(screen.getByRole('form', { name: `Perfil ${name}` })).toBeInTheDocument();
    }
    for (const tab of ['Schemas', 'Prompts']) await user.click(screen.getByRole('tab', { name: tab }));
    expect(errors).not.toHaveBeenCalled();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    errors.mockRestore();
  });
});
