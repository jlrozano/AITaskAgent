// Pestaña «Plantillas» de la biblioteca (RF-20, RF-24): lista, detalle con vista previa en lienzo de solo lectura, insertar en el
// paquete abierto, editar metadatos y parámetros, renombrar, borrar, importar y exportar.
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createMockApi, type MockApi, type MockApiOptions } from '../../api/mock';
import { AppProviders } from '../../app/providers';
import '../canvas/test/setupCanvas';
import { useHashRoute } from '../../shared/hooks/useHashRoute';
import { useWorkflow } from '../../state';
import { OpenPackage } from '../../test/OpenPackage';
import { ReadOnlyWorkflowCanvas } from '../canvas';
import { EnvironmentPanel } from '../environment';
import { ParametersForm } from '../inspector';
import { TemplateDialogs } from '../templates';
import { LibraryView } from './LibraryView';

function Host() {
  const [route, navigate] = useHashRoute();
  return <LibraryView route={route} navigate={navigate} ConfigPanel={EnvironmentPanel} TemplatePreview={ReadOnlyWorkflowCanvas} />;
}

function Doc() {
  const { document, layout } = useWorkflow();
  return (
    <>
      <span data-testid="steps">{document.steps.map((s) => s.id).join(',')}</span>
      <span data-testid="collapsed">{(layout.collapsed ?? []).join(',')}</span>
    </>
  );
}

function mount(hash = '#/library/templates', options: MockApiOptions = {}, withPackage = true) {
  window.location.hash = hash;
  const api: MockApi = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      {withPackage && <OpenPackage name="classify-and-route" />}
      <Host />
      <TemplateDialogs ParametersForm={ParametersForm} />
      <Doc />
    </AppProviders>,
  );
  return { api, user };
}

const list = () => screen.findByRole('list', { name: 'Plantillas' });
const item = async (name: string) => within(await list()).findByRole('button', { name: new RegExp(`^${name}`) });
const button = (name: string | RegExp) => screen.getByRole('button', { name });

beforeEach(() => window.localStorage.clear());
afterEach(() => vi.restoreAllMocks());

describe('Lista de plantillas', () => {
  it('muestra cada plantilla con su descripción, número de steps y parámetros', async () => {
    mount();
    const cuento = await item('ConCuentoActual');
    expect(cuento).toHaveTextContent('Antepone el último cuento');
    expect(cuento).toHaveTextContent('3 steps');
    expect(cuento).toHaveTextContent('parámetros: encabezado, perfil, promptSistema, claveGuardado, maxTokens');
    expect(await item('solo-script')).toHaveTextContent('sin parámetros');
    expect(screen.getByText('Elige una plantilla de la lista para ver sus parámetros y su vista previa.')).toBeInTheDocument();
  });

  it('elegir una plantilla pone su nombre en la URL y enseña parámetros, requisitos y lo que lleva', async () => {
    const { user } = mount();
    await user.click(await item('ConCuentoActual'));
    expect(window.location.hash).toBe('#/library/templates/ConCuentoActual');
    const table = await screen.findByRole('table', { name: 'Parámetros' });
    expect(within(table).getAllByRole('row')).toHaveLength(6);
    const perfil = within(table).getByRole('row', { name: /perfil/ });
    expect(perfil).toHaveTextContent('string (profile)');
    expect(perfil).toHaveTextContent('Perfil LLM');
    expect(within(table).getByRole('row', { name: /encabezado/ })).toHaveTextContent('"Petición"');
    expect(screen.getByLabelText('Requisitos')).toHaveTextContent(/Perfil a elegir en.*perfil.*Schemas.*Veredicto.*Prompts.*reviewer_prompt/);
    expect(screen.getByText(/Lleva consigo: schema Veredicto, prompt reviewer_prompt/)).toBeInTheDocument();
  });

  it('un nombre inexistente en la URL se dice', async () => {
    mount('#/library/templates/no-existe');
    expect(await screen.findByText(/No existe la plantilla «no-existe»/)).toBeInTheDocument();
  });
});

describe('Vista previa', () => {
  it('pinta los steps con el layout de la plantilla en un lienzo de solo lectura', async () => {
    const { user } = mount();
    await user.click(await item('ConCuentoActual'));
    const preview = await screen.findByLabelText('Vista previa de la plantilla');
    for (const id of ['contexto', 'responder', 'guardar']) expect(await within(preview).findByRole('button', { name: id })).toBeInTheDocument();
    expect(preview.querySelector('.react-flow__node.draggable, .react-flow__node.selectable')).toBeNull();
  });

  it('sin layout calcula el autolayout; con contenedores los pinta', async () => {
    const { user } = mount();
    await user.click(await item('solo-script'));
    expect(await within(await screen.findByLabelText('Vista previa de la plantilla')).findByRole('button', { name: 'pasar' })).toBeInTheDocument();
    await user.click(await item('repetir-hasta'));
    const preview = await screen.findByLabelText('Vista previa de la plantilla');
    expect(await within(preview).findByRole('group', { name: 'repetir' })).toBeInTheDocument();
    expect(within(preview).getByRole('button', { name: 'afinar' })).toBeInTheDocument();
  });

  it('plegar un contenedor en la vista previa no toca el documento ni el layout del paquete abierto', async () => {
    const { user } = mount();
    await waitFor(() => expect(screen.getByTestId('steps')).not.toHaveTextContent(/^$/));
    const steps = screen.getByTestId('steps').textContent;
    await user.click(await item('repetir-hasta'));
    const preview = await screen.findByLabelText('Vista previa de la plantilla');
    // En la vista previa los nodos no reciben el puntero (solo lectura): el botón se pulsa a pelo para comprobar el aislamiento.
    fireEvent.click(await within(preview).findByRole('button', { name: 'Plegar repetir' }));
    expect(within(preview).queryByRole('button', { name: 'afinar' })).not.toBeInTheDocument();
    expect(screen.getByTestId('collapsed')).toHaveTextContent('');
    expect(screen.getByTestId('steps').textContent).toBe(steps);
  });
});

describe('Insertar desde la biblioteca', () => {
  it('«Insertar en el paquete abierto…» abre el formulario y copia los steps al paquete', async () => {
    const { user } = mount('#/library/templates/solo-script');
    await waitFor(() => expect(screen.getByTestId('steps')).not.toHaveTextContent(/^$/));
    await user.click(await screen.findByRole('button', { name: 'Insertar en el paquete abierto…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Insertar «solo-script»' });
    await user.click(within(dialog).getByRole('button', { name: 'Insertar' }));
    await waitFor(() => expect(screen.getByTestId('steps').textContent).toMatch(/pasar$/));
  });

  it('sin paquete abierto está desactivado', async () => {
    mount('#/library/templates/solo-script', {}, false);
    expect(await screen.findByRole('button', { name: 'Insertar en el paquete abierto…' })).toBeDisabled();
  });
});

describe('Editar metadatos y parámetros', () => {
  it('cambia la descripción y un parámetro (sin tocar los steps) y la plantilla guardada lo refleja', async () => {
    const { api, user } = mount('#/library/templates/repetir-hasta');
    await user.click(await screen.findByRole('button', { name: 'Editar…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Editar «repetir-hasta»' });
    const description = within(dialog).getByLabelText('Descripción');
    await user.clear(description);
    await user.type(description, 'Nueva descripción');
    const def = within(dialog).getByLabelText('Valor por defecto (n)');
    await user.clear(def);
    await user.type(def, '7');
    const parameterDescription = within(dialog).getByLabelText('Descripción (n)');
    await user.clear(parameterDescription);
    await user.type(parameterDescription, 'Tope');
    await user.click(within(dialog).getByLabelText('Obligatorio (n)'));
    const before = await api.getTemplate('repetir-hasta');
    await user.click(within(dialog).getByRole('button', { name: 'Guardar cambios' }));
    expect(await screen.findByText(/«repetir-hasta» guardada. Los steps ya insertados no cambian./)).toBeInTheDocument();
    const after = await api.getTemplate('repetir-hasta');
    expect(after.template.description).toBe('Nueva descripción');
    expect(after.parameters?.properties?.n).toMatchObject({ type: 'integer', default: 7, minimum: 1, description: 'Tope' });
    expect(after.parameters?.required).toEqual(['n']);
    expect(after.template.steps).toEqual(before.template.steps);
    expect(after.layout).toEqual(before.layout);
  });

  it('un valor por defecto que no es del tipo bloquea; añadir un parámetro pide un nombre válido', async () => {
    const { user } = mount('#/library/templates/repetir-hasta');
    await user.click(await screen.findByRole('button', { name: 'Editar…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Editar «repetir-hasta»' });
    const def = within(dialog).getByLabelText('Valor por defecto (n)');
    await user.clear(def);
    await user.type(def, 'tres');
    expect(within(dialog).getByText('Debe ser un número.')).toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: 'Guardar cambios' })).toBeDisabled();
    await user.clear(def);
    await user.click(within(dialog).getByRole('button', { name: 'Añadir parámetro' }));
    const name = within(dialog).getByLabelText('Nombre (nuevo)');
    await user.type(name, 'steps');
    expect(within(dialog).getByText(/«steps» está reservado/)).toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: 'Guardar cambios' })).toBeDisabled();
  });

  it('quitar un parámetro que los steps referencian lo rechaza el servidor y se dice en el diálogo', async () => {
    const { user } = mount('#/library/templates/repetir-hasta');
    await user.click(await screen.findByRole('button', { name: 'Editar…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Editar «repetir-hasta»' });
    await user.click(within(dialog).getByRole('button', { name: 'Quitar n' }));
    await user.click(within(dialog).getByRole('button', { name: 'Guardar cambios' }));
    expect(await within(dialog).findByRole('list', { name: 'Errores al guardar' })).toHaveTextContent(/el parámetro «n» no está declarado/);
  });

  it('guardar la edición de una plantilla con schemas o prompts los conserva (el servidor mantiene lo que no se envía)', async () => {
    const { api, user } = mount('#/library/templates/ConCuentoActual');
    await user.click(await screen.findByRole('button', { name: 'Editar…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Editar «ConCuentoActual»' });
    expect(within(dialog).queryByLabelText(/Entiendo que guardar descarta/)).not.toBeInTheDocument();
    const before = await api.getTemplate('ConCuentoActual');
    expect(before.schemas.length + before.prompts.length).toBeGreaterThan(0);
    await user.click(within(dialog).getByRole('button', { name: 'Guardar cambios' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    const saved = await api.getTemplate('ConCuentoActual');
    expect(saved.schemas).toEqual(before.schemas);
    expect(saved.prompts).toEqual(before.prompts);
  });
});

describe('Renombrar, borrar, importar y exportar', () => {
  it('renombra: la lista y la URL siguen al nuevo nombre y uno repetido no se admite', async () => {
    const { api, user } = mount('#/library/templates/solo-script');
    await user.click(await screen.findByRole('button', { name: 'Renombrar…' }));
    const dialog = screen.getByRole('dialog', { name: 'Renombrar plantilla' });
    const field = within(dialog).getByLabelText('Nombre de la plantilla');
    await user.clear(field);
    await user.type(field, 'REPETIR-HASTA');
    expect(within(dialog).getByText(/Ya existe una plantilla llamada/)).toBeInTheDocument();
    await user.clear(field);
    await user.type(field, 'sencilla');
    await user.click(within(dialog).getByRole('button', { name: 'Renombrar' }));
    expect(await item('sencilla')).toBeInTheDocument();
    await waitFor(() => expect(window.location.hash).toBe('#/library/templates/sencilla'));
    expect((await api.listLibraryTemplates()).map((t) => t.name)).not.toContain('solo-script');
  });

  it('borra tras confirmar, sin afectar a ningún paquete', async () => {
    const { api, user } = mount('#/library/templates/solo-script');
    await user.click(await screen.findByRole('button', { name: 'Borrar…' }));
    const dialog = screen.getByRole('dialog', { name: 'Borrar plantilla' });
    expect(dialog).toHaveTextContent('No afecta a ningún paquete');
    await user.click(within(dialog).getByRole('button', { name: 'Borrar' }));
    await waitFor(() => expect(within(screen.getByRole('list', { name: 'Plantillas' })).queryByRole('button', { name: /^solo-script/ })).not.toBeInTheDocument());
    expect(window.location.hash).toBe('#/library/templates');
    expect((await api.listPackages()).length).toBeGreaterThan(0);
  });

  it('importa un zip con el nombre elegido y exporta la plantilla elegida', async () => {
    const createUrl = vi.fn(() => 'blob:fake');
    Object.assign(URL, { createObjectURL: createUrl, revokeObjectURL: vi.fn() });
    const { api, user } = mount();
    await item('solo-script');
    await user.upload(screen.getByLabelText('Elegir una plantilla .zip'), new File(['zip'], 'Mi Plantilla.zip'));
    const dialog = screen.getByRole('dialog', { name: 'Importar plantilla' });
    const field = within(dialog).getByLabelText('Nombre de la plantilla');
    expect(field).toHaveValue('Mi-Plantilla');
    await user.click(within(dialog).getByRole('button', { name: 'Importar' }));
    expect(await item('Mi-Plantilla')).toBeInTheDocument();
    expect((await api.listLibraryTemplates()).map((t) => t.name)).toContain('Mi-Plantilla');
    await user.click(button('Exportar .zip'));
    await waitFor(() => expect(createUrl).toHaveBeenCalledTimes(1));
  });

  it('un zip de más de 20 MiB se rechaza antes de subirlo', async () => {
    const { api, user } = mount();
    await item('solo-script');
    const spy = vi.spyOn(api, 'importLibraryItem');
    const big = new File(['x'], 'grande.zip');
    Object.defineProperty(big, 'size', { value: 21 * 1024 * 1024 });
    await user.upload(screen.getByLabelText('Elegir una plantilla .zip'), big);
    await user.click(within(screen.getByRole('dialog', { name: 'Importar plantilla' })).getByRole('button', { name: 'Importar' }));
    expect(await screen.findByText('El zip supera el límite de 20 MiB.')).toBeInTheDocument();
    expect(spy).not.toHaveBeenCalled();
  });
});
