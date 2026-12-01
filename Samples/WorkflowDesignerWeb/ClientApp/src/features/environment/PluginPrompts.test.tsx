// Prompts de plugins (§25.10): la sección «De plugins» de la pestaña Prompts los lista por plugin, se leen y no se pueden cambiar, y un rol
// puede elegirlos como SystemPrompt. Sobre la API simulada con el estado de demostración (CodebaseAnalysis cargado, con plantillas).
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { createMockApi } from '../../api/mock';
import { AppProviders } from '../../app/providers';
import { OpenPackage } from '../../test/OpenPackage';
import { EnvironmentPanel } from './EnvironmentPanel';
import { PluginPromptsSection } from './PluginPromptsSection';

function renderPanel() {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0, plugins: { demo: true } });
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <OpenPackage name="classify-and-route" />
      <EnvironmentPanel />
    </AppProviders>,
  );
  return { api, user };
}

describe('PluginPromptsSection', () => {
  it('no pinta nada sin prompts de plugins', () => {
    const { container } = render(<PluginPromptsSection groups={[]} load={vi.fn()} packagePrompts={[]} />);
    expect(container).toBeEmptyDOMElement();
  });

  it('avisa de un prompt que el del paquete con el mismo nombre tapa', () => {
    render(<PluginPromptsSection groups={[{ id: 'P', names: ['a', 'B'] }]} load={vi.fn()} packagePrompts={['b']} />);
    expect(screen.getByRole('button', { name: /^B/ })).toHaveTextContent('tapado por el del paquete');
    expect(screen.getByRole('button', { name: 'a' })).not.toHaveTextContent('tapado');
  });

  it('un fallo al leer se muestra como error, sin romper la lista', async () => {
    const user = userEvent.setup();
    render(<PluginPromptsSection groups={[{ id: 'P', names: ['a'] }]} load={() => Promise.reject(new Error('boom'))} packagePrompts={[]} />);
    await user.click(screen.getByRole('button', { name: 'a' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('boom');
  });
});

describe('Prompts de plugins en la configuración', () => {
  it('la pestaña Prompts los lista por plugin con la marca «Plugin», se abren en solo lectura y no tienen borrar ni guardar', async () => {
    const { user } = renderPanel();
    await user.click(await screen.findByRole('tab', { name: 'Prompts' }));

    const section = await screen.findByRole('region', { name: 'Prompts de plugins' });
    expect(within(section).getByRole('heading', { name: 'De plugins' })).toBeInTheDocument();
    expect(within(section).getByText('CodebaseAnalysis')).toBeInTheDocument();
    expect(within(section).getAllByText('Plugin').length).toBeGreaterThan(0);
    const list = within(section).getByRole('list', { name: 'Prompts de CodebaseAnalysis' });
    expect(within(list).getAllByRole('button').map((b) => b.textContent)).toEqual(['_common_rules', 'report_errores_prompt', 'report_errores_system']);

    await user.click(within(list).getByRole('button', { name: 'report_errores_system' }));
    const text = await within(section).findByRole('textbox', { name: /report_errores_system/ });
    expect(text).toHaveAttribute('readonly');
    expect((text as HTMLTextAreaElement).value).toContain('auditor de código');
    await user.type(text, 'cambio');
    expect((text as HTMLTextAreaElement).value).not.toContain('cambio');
    // Nada que borrar, renombrar o guardar dentro de la sección; el panel sigue sin cambios pendientes.
    expect(within(section).queryByRole('button', { name: /borrar|renombrar|guardar/i })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Guardar' })).toBeDisabled();
  });

  it('un rol puede elegir un prompt de plugin como SystemPrompt desde su selector', async () => {
    const { user } = renderPanel();
    await user.click(await screen.findByRole('tab', { name: 'Roles' }));
    const picker = await screen.findByLabelText('Usar plantilla como SystemPrompt');
    await waitFor(() => expect(within(picker).getByRole('option', { name: 'report_errores_system' })).toBeInTheDocument());
    expect(within(picker).getByRole('group', { name: 'Plugin CodebaseAnalysis' })).toBeInTheDocument();

    await user.selectOptions(picker, 'report_errores_system');
    expect(screen.getByLabelText('SystemPrompt')).toHaveValue('report_errores_system');
  });
});
