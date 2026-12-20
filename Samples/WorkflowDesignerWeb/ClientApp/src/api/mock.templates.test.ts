// La API simulada de plantillas imita lo que el backend hará (especificación §6.3 y §7; casos de aceptación 22-29).
import { describe, expect, it } from 'vitest';
import { createMockApi, type MockApiOptions } from './mock';
import { mockPackageId } from './mockPackages';
import type { StepNodeDto, WorkflowDocumentDto } from './types';

const PKG = mockPackageId('classify-and-route');
const mount = async (options: MockApiOptions = {}) => {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
  await api.openPackage(PKG);
  return api;
};
const cuento = { perfil: 'Writer', promptSistema: 'classify' };
const ids = (steps: StepNodeDto[]) => steps.map((s) => s.id);

describe('mock: biblioteca de plantillas', () => {
  it('lista las sembradas con pasos, parámetros, requisitos y hash', async () => {
    const api = await mount();
    const list = await api.listLibraryTemplates();
    expect(list.map((t) => t.name)).toEqual(['ConCuentoActual', 'repetir-hasta', 'solo-script']);
    const cuentoItem = list[0]!;
    expect(cuentoItem).toMatchObject({ kind: 'template', steps: 3, parameters: ['encabezado', 'perfil', 'promptSistema', 'claveGuardado', 'maxTokens'] });
    expect(cuentoItem.requires).toMatchObject({ profileParameters: ['perfil'], schemas: ['Veredicto'], prompts: ['reviewer_prompt'] });
    expect(cuentoItem.sha256).toMatch(/^[0-9a-f]{64}$/);
    expect(list[1]!.steps).toBe(3);
  });

  it('GET trae la plantilla, su layout y lo que lleva', async () => {
    const api = await mount();
    const detail = await api.getTemplate('ConCuentoActual');
    expect(detail.template.steps).toHaveLength(3);
    expect(detail.layout?.positions.responder).toEqual({ x: 0, y: 130 });
    expect(detail.schemas).toEqual(['Veredicto']);
    expect(detail.prompts).toEqual(['reviewer_prompt']);
    await expect(api.getTemplate('nada')).rejects.toMatchObject({ status: 404, code: 'library_item_not_found' });
  });

  it('renombrar, borrar, importar y exportar no tocan ningún paquete', async () => {
    const api = await mount();
    const before = await api.getWorkflow(PKG);
    await api.renameLibraryItem('templates', 'solo-script', 'solo');
    await expect(api.renameLibraryItem('templates', 'solo', 'repetir-hasta')).rejects.toMatchObject({ status: 409, code: 'library_name_conflict' });
    expect((await api.exportLibraryItem('templates', 'solo')).fileName).toBe('solo.zip');
    const imported = await api.importLibraryItem('templates', new Blob(['zip']), 'traida');
    expect(imported).toMatchObject({ name: 'traida', kind: 'template' });
    await expect(api.importLibraryItem('templates', new Blob([]), 'vacia')).rejects.toMatchObject({ status: 422 });
    await api.deleteLibraryItem('templates', 'solo');
    expect((await api.listLibraryTemplates()).map((t) => t.name)).toEqual(['ConCuentoActual', 'repetir-hasta', 'traida']);
    expect(await api.getWorkflow(PKG)).toEqual(before);
  });

  it('PUT reemplaza el contenido; una referencia a un parámetro que no existe es 422 invalid_template', async () => {
    const api = await mount();
    const detail = await api.getTemplate('repetir-hasta');
    await api.saveTemplate('repetir-hasta', { description: 'Otra', parameters: detail.parameters, steps: detail.template.steps, layout: detail.layout, schemas: {}, prompts: {} });
    expect((await api.getTemplate('repetir-hasta')).template.description).toBe('Otra');
    await expect(api.saveTemplate('repetir-hasta', { parameters: null, steps: detail.template.steps, schemas: {}, prompts: {} })).rejects.toMatchObject({ status: 422, code: 'invalid_template' });
  });
});

describe('mock: insertar (instantiate)', () => {
  it('caso 22: dos inserciones remapean los ids a contexto, contexto_2…, sin ${{ en el resultado', async () => {
    const api = await mount();
    const first = await api.instantiateTemplate('ConCuentoActual', { package: PKG, params: cuento });
    const second = await api.instantiateTemplate('ConCuentoActual', { package: PKG, params: cuento, existingIds: first.stepIds });
    expect(ids(first.steps)).toEqual(['contexto', 'responder', 'guardar']);
    expect(ids(second.steps)).toEqual(['contexto_2', 'responder_2', 'guardar_2']);
    expect(JSON.stringify([first.steps, second.steps])).not.toContain('${{');
  });

  it('caso 23: con prefijo todos los ids pasan a prefijo_id; un prefijo inválido es 400', async () => {
    const api = await mount();
    const result = await api.instantiateTemplate('ConCuentoActual', { package: PKG, params: cuento, prefix: 'revisar' });
    expect(result.stepIds).toEqual(['revisar_contexto', 'revisar_responder', 'revisar_guardar']);
    await expect(api.instantiateTemplate('ConCuentoActual', { package: PKG, params: cuento, prefix: '1 mal' })).rejects.toMatchObject({ status: 400 });
  });

  it('caso 24: un valor completo conserva su tipo, uno de otro tipo se rechaza y un opcional ausente quita la propiedad', async () => {
    const api = await mount();
    const typed = await api.instantiateTemplate('repetir-hasta', { package: PKG, params: { n: 5 } });
    expect(typed.steps[0]!.properties.maxIterations).toBe(5);
    const byDefault = await api.instantiateTemplate('repetir-hasta', { package: PKG, existingIds: typed.stepIds });
    expect(byDefault.steps[0]!.properties.maxIterations).toBe(3);
    const text = await api.instantiateTemplate('repetir-hasta', { package: PKG, params: { n: '3' } }).catch((e: unknown) => e);
    expect(text).toMatchObject({ status: 422, code: 'invalid_parameters' });
    const withoutTokens = await api.instantiateTemplate('ConCuentoActual', { package: PKG, params: cuento });
    expect(withoutTokens.steps[1]!.properties).not.toHaveProperty('maxTokens');
    const withTokens = await api.instantiateTemplate('ConCuentoActual', { package: PKG, params: { ...cuento, maxTokens: 800 }, existingIds: withoutTokens.stepIds });
    expect(withTokens.steps[1]!.properties.maxTokens).toBe(800);
  });

  it('un obligatorio sin valor y un parámetro desconocido son 422 con la lista por parámetro y no escriben nada', async () => {
    const api = await mount();
    const error = (await api.instantiateTemplate('ConCuentoActual', { package: PKG, params: { perfil: 'Writer', nada: 1 } }).catch((e: unknown) => e)) as { errors: { parameter: string }[] };
    expect(error.errors.map((e) => e.parameter).sort()).toEqual(['nada', 'promptSistema']);
    expect(await api.listSchemas(PKG)).not.toContain('Veredicto');
    expect(await api.getTemplateOrigins(PKG)).toEqual([]);
  });

  it('caso 25: el prompt copiado lleva el valor; con otro valor y el mismo nombre se crea nombre_2 y el step lo referencia', async () => {
    const api = await mount();
    const first = await api.instantiateTemplate('ConCuentoActual', { package: PKG, params: { ...cuento, encabezado: 'Uno' } });
    expect(first.resources.prompts).toEqual(['reviewer_prompt']);
    expect((await api.getPrompt(PKG, 'reviewer_prompt')).text).toContain('Título: Uno');
    const second = await api.instantiateTemplate('ConCuentoActual', { package: PKG, params: { ...cuento, encabezado: 'Dos' }, existingIds: first.stepIds });
    expect(second.resources.renamed).toEqual({ 'prompts/reviewer_prompt': 'reviewer_prompt_2' });
    expect(second.steps[1]!.properties.userPrompt).toBe('reviewer_prompt_2');
    expect((await api.getPrompt(PKG, 'reviewer_prompt_2')).text).toContain('Título: Dos');
    const same = await api.instantiateTemplate('ConCuentoActual', { package: PKG, params: { ...cuento, encabezado: 'Uno' }, existingIds: [...first.stepIds, ...second.stepIds] });
    expect(same.resources.reused).toContain('prompts/reviewer_prompt');
  });

  it('caso 26: un schema igual al del paquete se reutiliza y uno distinto se copia como nombre_2 con las referencias actualizadas', async () => {
    const api = await mount();
    const copied = await api.instantiateTemplate('ConCuentoActual', { package: PKG, params: cuento });
    expect(copied.resources.schemas).toEqual(['Veredicto']);
    expect(copied.steps[1]!.outputSchema).toBe('Veredicto');
    const reused = await api.instantiateTemplate('ConCuentoActual', { package: PKG, params: cuento, existingIds: copied.stepIds });
    expect(reused.resources.reused).toContain('schemas/Veredicto');
    await api.saveSchema(PKG, 'Veredicto', { type: 'object', properties: { otro: { type: 'string' } } });
    const renamed = await api.instantiateTemplate('ConCuentoActual', { package: PKG, params: cuento, existingIds: [...copied.stepIds, ...reused.stepIds], prefix: 'x' });
    expect(renamed.resources.renamed).toEqual({ 'schemas/Veredicto': 'Veredicto_2' });
    expect(renamed.steps[1]!.outputSchema).toBe('Veredicto_2');
    expect(await api.listSchemas(PKG)).toContain('Veredicto_2');
  });

  it('caso 27: un perfil inexistente avisa con los perfiles del paquete y la inserción procede', async () => {
    const api = await mount();
    const result = await api.instantiateTemplate('ConCuentoActual', { package: PKG, params: { perfil: 'Fantasma', promptSistema: 'classify' } });
    expect(result.warnings.join(' ')).toMatch(/«Fantasma» no existe.*Classifier, Writer/);
    expect(result.stepIds).toHaveLength(3);
  });

  it('el layout de la plantilla viene desplazado a (x, y) en las raíces y sin tocar los anidados', async () => {
    const api = await mount();
    const result = await api.instantiateTemplate('repetir-hasta', { package: PKG, x: 100, y: 50 });
    expect(result.layout?.positions).toEqual({ repetir: { x: 100, y: 50 }, afinar: { x: 20, y: 50 }, cortar: { x: 20, y: 150 } });
  });

  it('deja la copia de trabajo con cambios y anota el origen; el paquete debe estar abierto', async () => {
    const api = await mount();
    await api.instantiateTemplate('solo-script', { package: PKG });
    const origins = await api.getTemplateOrigins(PKG);
    expect(origins).toMatchObject([{ template: 'solo-script', stepIds: ['pasar'], status: 'unchanged' }]);
    await expect(api.instantiateTemplate('solo-script', { package: mockPackageId('refine-loop') })).rejects.toMatchObject({ status: 404 });
  });

  it('con el paquete no confiable no se comprueban las tools: avisa', async () => {
    const api = await mount({ untrusted: ['classify-and-route'] });
    await api.saveTemplate('solo-script', { steps: [{ id: 'pedir', type: 'LlmStep', properties: { tools: ['read_file'] } }], schemas: {}, prompts: {} });
    const result = await api.instantiateTemplate('solo-script', { package: PKG });
    expect(result.warnings.join(' ')).toMatch(/No se han comprobado las tools/);
  });

  it('caso 29: cambiar la plantilla tras insertarla deja el paquete como está y el origen pasa a «changed»; borrarla, a «missing»; renombrar no cambia nada', async () => {
    const api = await mount();
    await api.instantiateTemplate('repetir-hasta', { package: PKG });
    const detail = await api.getTemplate('repetir-hasta');
    const before = await api.getWorkflow(PKG);
    await api.renameLibraryItem('templates', 'repetir-hasta', 'bucle');
    expect((await api.getTemplateOrigins(PKG))[0]!.status).toBe('unchanged');
    await api.saveTemplate('bucle', { description: 'Cambiada', parameters: detail.parameters, steps: detail.template.steps, layout: detail.layout, schemas: {}, prompts: {} });
    expect((await api.getTemplateOrigins(PKG))[0]!.status).toBe('changed');
    expect(await api.getWorkflow(PKG)).toEqual(before);
    await api.deleteLibraryItem('templates', 'bucle');
    expect((await api.getTemplateOrigins(PKG))[0]!.status).toBe('missing');
  });
});

describe('mock: guardar como plantilla', () => {
  const withSteps = async () => {
    const api = await mount();
    const document: WorkflowDocumentDto = {
      name: 'doc',
      steps: [
        { id: 'a', type: 'ScriptStep', properties: { script: 'context.set("draft1", input);\nreturn input;' } },
        { id: 'b', type: 'LlmStep', outputSchema: 'Classification', properties: { profileName: 'Classifier', userPrompt: 'classify' } },
        { id: 'c', type: 'LoopStep', properties: { maxIterations: 4 }, containers: { steps: [{ id: 'c1', type: 'ScriptStep', properties: { script: 'return context.get("draft1");' } }] } },
      ],
    };
    return { api, document };
  };

  it('suggest propone perfiles (marcados), prompts, maxIterations y claves de contexto (sin marcar) y lo que se copiaría', async () => {
    const { api, document } = await withSteps();
    const info = await api.suggestTemplate({ package: PKG, stepIds: ['a', 'b', 'c'], document });
    expect(info.stepIds).toEqual(['a', 'b', 'c']);
    expect(info.candidates.map((c) => [c.kind, c.suggestedName, c.selected])).toEqual([
      ['contextKey', 'draft1', false],
      ['profile', 'perfil', true],
      ['prompt', 'userPrompt', false],
      ['maxIterations', 'maxIterations', false],
    ]);
    expect(info.schemas).toEqual(['Classification']);
    expect(info.prompts).toEqual(['classify']);
  });

  it('suggest rechaza lo que no es un step o hermanos consecutivos (422 invalid_selection)', async () => {
    const { api, document } = await withSteps();
    await expect(api.suggestTemplate({ package: PKG, stepIds: ['a', 'c'], document })).rejects.toMatchObject({ status: 422, code: 'invalid_selection' });
    await expect(api.suggestTemplate({ package: PKG, stepIds: ['a', 'c1'], document })).rejects.toMatchObject({ code: 'invalid_selection' });
  });

  it('caso 28: aceptar draft1 como parámetro produce ${{ params.… }} con ese valor por defecto, y insertar sin valores reproduce la selección', async () => {
    const { api, document } = await withSteps();
    await api.createTemplate({
      name: 'borrador',
      fromPackage: PKG,
      stepIds: ['a', 'b', 'c'],
      document,
      parameters: [
        { key: 'contextKey:draft1', name: 'clave' },
        { key: 'profileName:b', name: 'perfil', description: 'Quién responde' },
      ],
    });
    const detail = await api.getTemplate('borrador');
    expect(detail.template.steps[0]!.properties.script).toContain('${{ params.clave }}');
    expect(detail.template.steps[1]!.properties.profileName).toBe('${{ params.perfil }}');
    expect(detail.parameters?.properties?.clave).toMatchObject({ type: 'string', default: 'draft1' });
    expect(detail.parameters?.properties?.perfil).toMatchObject({ default: 'Classifier', 'x-editor': 'profile', description: 'Quién responde' });
    expect(detail.schemas).toEqual(['Classification']);
    expect(detail.prompts).toEqual(['classify']);
    const again = await api.instantiateTemplate('borrador', { package: PKG, prefix: 'copia' });
    expect(again.steps[0]!.properties.script).toBe(document.steps[0]!.properties.script);
    expect(again.steps[1]!.properties.profileName).toBe('Classifier');
  });

  it('valida nombres de parámetro y de plantilla, y pide overwrite para reemplazar', async () => {
    const { api, document } = await withSteps();
    const base = { fromPackage: PKG, stepIds: ['b'], document, parameters: [{ key: 'profileName:b', name: 'id' }] };
    await expect(api.createTemplate({ name: 'x', ...base })).rejects.toMatchObject({ status: 422, code: 'invalid_template' });
    await expect(api.createTemplate({ name: 'x', ...base, parameters: [{ key: 'nada', name: 'perfil' }] })).rejects.toMatchObject({ code: 'invalid_template' });
    await expect(api.createTemplate({ name: 'ConCuentoActual', ...base, parameters: [] })).rejects.toMatchObject({ status: 409, code: 'library_name_conflict' });
    await expect(api.createTemplate({ name: 'ConCuentoActual', ...base, parameters: [], overwrite: true })).resolves.toMatchObject({ name: 'ConCuentoActual' });
    await expect(api.createTemplate({ name: '../mal', ...base, parameters: [] })).rejects.toMatchObject({ status: 400 });
  });
});
