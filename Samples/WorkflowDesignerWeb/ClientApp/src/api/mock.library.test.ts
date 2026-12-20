// La API simulada de claves y biblioteca imita lo que el backend hará (especificación §5, §6.2 y §9.2).
import { describe, expect, it } from 'vitest';
import { createMockApi, type MockApiOptions } from './mock';
import { mockPackageId } from './mockPackages';
import type { EnvironmentDto } from './types';

const PKG = mockPackageId('classify-and-route');
const mount = (options: MockApiOptions = {}) => createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
const locked = { unlocked: false, source: null, hasEncryptedSecrets: true } as const;

describe('mock: contraseña maestra', () => {
  it('unlock con la contraseña correcta desbloquea; con otra, 422 wrong_master_key y sigue bloqueado', async () => {
    const api = mount({ secrets: { ...locked, password: 'maestra' } });
    expect(await api.getSecretsStatus()).toMatchObject({ unlocked: false, hasEncryptedSecrets: true });
    await expect(api.unlockSecrets('mal')).rejects.toMatchObject({ status: 422, code: 'wrong_master_key' });
    expect((await api.getSecretsStatus()).unlocked).toBe(false);
    expect(await api.unlockSecrets('maestra')).toMatchObject({ unlocked: true, source: 'session' });
    expect(await api.lockSecrets()).toMatchObject({ unlocked: false, source: null });
  });

  it('la primera vez, la contraseña que se envía pasa a ser la maestra', async () => {
    const api = mount({ secrets: { unlocked: false, source: null, hasEncryptedSecrets: false, firstTime: true } });
    expect(await api.unlockSecrets('nueva')).toMatchObject({ unlocked: true, firstTime: false });
    await api.lockSecrets();
    await expect(api.unlockSecrets('otra')).rejects.toMatchObject({ code: 'wrong_master_key' });
    expect((await api.unlockSecrets('nueva')).unlocked).toBe(true);
  });

  it('bloqueado con claves cifradas: ejecutar y abrir sesión dan 423, y validar devuelve el error; desbloquear lo arregla', async () => {
    const api = mount({ secrets: locked });
    await api.openPackage(PKG);
    await expect(api.startRun({ package: PKG, source: 'working', input: {} })).rejects.toMatchObject({ status: 423, code: 'secrets_locked' });
    await expect(api.createSession({ package: PKG })).rejects.toMatchObject({ status: 423, code: 'secrets_locked' });
    const document = (await api.getWorkflow(PKG)).document;
    const result = await api.validate(PKG, document);
    expect(result.errors.map((e) => e.message).join()).toMatch(/Claves bloqueadas/);
    await api.unlockSecrets('maestra');
    await expect(api.startRun({ package: PKG, source: 'working', input: {} })).resolves.toHaveProperty('runId');
  });

  it('un workflow sin LLM se ejecuta sin contraseña (caso 18)', async () => {
    const api = mount({ secrets: locked });
    const id = (await api.createPackage({ name: 'solo-script' })).id!;
    await api.openPackage(id);
    const document = { name: 'solo-script', steps: [{ id: 's', type: 'ScriptStep', properties: { script: 'return input;' } }] };
    await expect(api.startRun({ package: id, source: 'working', document, input: {} })).resolves.toHaveProperty('runId');
  });

  it('sin contraseña, guardar una clave literal nueva es 423; con `${VAR}` no hace falta', async () => {
    const api = mount({ secrets: { unlocked: false, source: null, hasEncryptedSecrets: false, firstTime: true } });
    const id = (await api.createPackage({ name: 'limpio', fromConfig: 'default' })).id!;
    await api.openPackage(id);
    const env = await api.getConfig(id);
    const withKey: EnvironmentDto = { ...env, Providers: { ...env.Providers, OpenRouterBase: { ...env.Providers.OpenRouterBase!, ApiKey: 'sk-nueva' } } };
    await expect(api.saveConfig(id, withKey)).rejects.toMatchObject({ status: 423, code: 'secrets_locked' });
    await expect(api.saveConfig(id, env)).resolves.toEqual([]);
    await api.unlockSecrets('maestra');
    await expect(api.saveConfig(id, withKey)).resolves.toEqual([]);
    expect((await api.getConfig(id)).Providers.OpenRouterBase!.ApiKey).toBe('********');
  });

  it('guardar un paquete con claves sin contraseña devuelve el aviso de «sin contraseña maestra»', async () => {
    const api = mount({ secrets: { unlocked: false, source: null, hasEncryptedSecrets: false } });
    const created = await api.createPackage({ name: 'con-clave', fromConfig: 'con-claves' });
    await api.openPackage(created.id!);
    const { warnings } = await api.savePackage(created.id!);
    expect(warnings.join()).toMatch(/Sin contraseña maestra/);
  });

  it('un paquete sin claves se guarda sin avisos aunque no haya contraseña', async () => {
    const api = mount({ secrets: { unlocked: false, source: null, hasEncryptedSecrets: false } });
    const id = (await api.createPackage({ name: 'limpio', fromConfig: 'default' })).id!;
    await api.openPackage(id);
    expect(await api.savePackage(id)).toEqual({ warnings: [] });
  });
});

describe('mock: exportar sin claves', () => {
  it('cada clave pasa a una variable WD_<SERVIDOR>_<CLAVE> y se listan las variables a aportar', async () => {
    const api = mount();
    const created = await api.createPackage({ name: 'con-clave', fromConfig: 'con-claves' });
    const exported = await api.exportPackage(created.id!, 'strip');
    expect(exported.requiredVariables).toEqual(['WD_DOCS_DOCS_TOKEN', 'WD_OPENROUTERBASE_APIKEY']);
    const content = await exported.blob.text();
    expect(content).toContain('${WD_OPENROUTERBASE_APIKEY}');
    expect(content).not.toContain('********');
    expect((await api.exportPackage(created.id!, 'keep')).requiredVariables).toEqual([]);
  });
});

describe('mock: biblioteca de configuraciones', () => {
  it('lista las sembradas y crea un paquete con la configuración elegida; una inexistente es 404', async () => {
    const api = mount();
    const items = await api.listLibraryConfigs();
    expect(items.map((i) => i.name)).toEqual(['con-claves', 'default', 'otro-equipo']);
    expect(items.find((i) => i.name === 'con-claves')).toMatchObject({ kind: 'config', hasSecrets: true });
    const created = await api.createPackage({ name: 'nuevo', fromConfig: 'con-claves' });
    expect(created.hasSecrets).toBe(true);
    await api.openPackage(created.id!);
    expect((await api.getConfig(created.id!)).Providers.OpenRouterBase!.ApiKey).toBe('********');
    await expect(api.createPackage({ name: 'otro', fromConfig: 'no-existe' })).rejects.toMatchObject({ status: 404, code: 'library_item_not_found' });
  });

  it('guardar como configuración: con claves las copia y sin claves las cambia por variables', async () => {
    const api = mount();
    const created = await api.createPackage({ name: 'origen', fromConfig: 'con-claves' });
    await api.openPackage(created.id!);
    const keep = await api.createLibraryConfig({ name: 'copia-con', fromPackage: created.id!, secrets: 'keep' });
    expect(keep).toMatchObject({ name: 'copia-con', hasSecrets: true });
    expect((await api.getLibraryConfig('copia-con')).Providers.OpenRouterBase!.ApiKey).toBe('********');
    const strip = await api.createLibraryConfig({ name: 'copia-sin', fromPackage: created.id!, secrets: 'strip' });
    // Como el servidor real, guardar «sin claves» no lista las variables: se leen de la configuración o al exportar con strip.
    expect(strip).toMatchObject({ hasSecrets: false });
    expect(strip).not.toHaveProperty('requiredVariables');
    expect((await api.getLibraryConfig('copia-sin')).Providers.OpenRouterBase!.ApiKey).toBe('${WD_OPENROUTERBASE_APIKEY}');
    await expect(api.createLibraryConfig({ name: 'COPIA-CON', fromPackage: created.id!, secrets: 'keep' })).rejects.toMatchObject({ status: 409, code: 'library_name_conflict' });
    await expect(api.createLibraryConfig({ name: 'x', fromPackage: mockPackageId('refine-loop'), secrets: 'keep' })).rejects.toMatchObject({ status: 404 });
  });

  it('editar una configuración aplica el contrato de las claves; renombrar, borrar y exportar', async () => {
    const api = mount();
    const env = await api.getLibraryConfig('default');
    await api.saveLibraryConfig('default', { ...env, DefaultProfile: 'Writer' });
    expect((await api.getLibraryConfig('default')).DefaultProfile).toBe('Writer');
    await expect(api.saveLibraryConfig('default', { ...env, Profiles: { X: { Provider: 'NoExiste', Model: 'm' } } })).rejects.toMatchObject({ status: 400 });
    await api.renameLibraryItem('configs', 'default', 'principal');
    expect((await api.listLibraryConfigs()).map((i) => i.name)).toContain('principal');
    await expect(api.getLibraryConfig('default')).rejects.toMatchObject({ status: 404 });
    await expect(api.renameLibraryItem('configs', 'principal', 'con-claves')).rejects.toMatchObject({ status: 409 });
    expect((await api.exportLibraryItem('configs', 'principal')).fileName).toBe('principal.zip');
    await api.deleteLibraryConfig('principal');
    await expect(api.deleteLibraryConfig('principal')).rejects.toMatchObject({ status: 404 });
  });

  it('importar: un zip vacío es 422 y uno válido aparece en la lista', async () => {
    const api = mount();
    await expect(api.importLibraryItem('configs', new Blob([]), 'x')).rejects.toMatchObject({ status: 422 });
    await api.importLibraryItem('configs', new Blob(['zip']), 'traida');
    expect((await api.listLibraryConfigs()).map((i) => i.name)).toContain('traida');
  });

  it('exportar una configuración sin claves lista las variables a aportar', async () => {
    const api = mount();
    expect((await api.exportLibraryItem('configs', 'con-claves', 'strip')).requiredVariables).toEqual(['WD_DOCS_DOCS_TOKEN', 'WD_OPENROUTERBASE_APIKEY']);
    expect((await api.exportLibraryItem('configs', 'con-claves')).requiredVariables).toEqual([]);
  });

  it('aplicar una configuración con MCP o carpetas deja el paquete sin confiar (el servidor no registra confianza)', async () => {
    const api = mount();
    await api.openPackage(PKG);
    expect((await api.getTrust(PKG)).trusted).toBe(true);
    await api.applyLibraryConfig('default', { package: PKG, mode: 'replace' });
    expect(await api.getTrust(PKG)).toMatchObject({ required: true, trusted: false });
    await expect(api.startRun({ package: PKG, source: 'working', input: {} })).rejects.toMatchObject({ status: 403, code: 'untrusted_package' });
  });

  it('aplicar «reemplazar» deja la configuración de la biblioteca y el paquete sin guardar', async () => {
    const api = mount();
    await api.openPackage(PKG);
    const result = await api.applyLibraryConfig('con-claves', { package: PKG, mode: 'replace' });
    expect(result).toMatchObject({ mode: 'replace', conflicts: [], reenter: [] });
    expect((await api.getConfig(PKG)).Providers.OpenRouterBase!.ApiKey).toBe('********');
    await expect(api.applyLibraryConfig('con-claves', { package: mockPackageId('refine-loop'), mode: 'replace' })).rejects.toMatchObject({ status: 404 });
  });

  it('aplicar «combinar» añade lo que falta, conserva lo del paquete y lista los conflictos', async () => {
    const api = mount();
    await api.openPackage(PKG);
    const base = await api.getConfig(PKG);
    // El paquete tiene OpenRouterBase con `${…}`; la de la biblioteca trae una clave: mismo nombre, distinto contenido.
    const result = await api.applyLibraryConfig('con-claves', { package: PKG, mode: 'merge' });
    expect(result.conflicts).toContainEqual({ kind: 'provider', name: 'OpenRouterBase' });
    expect((await api.getConfig(PKG)).Providers.OpenRouterBase!.ApiKey).toBe(base.Providers.OpenRouterBase!.ApiKey);
    // Combinar con un paquete sin proveedores sí los copia.
    const empty = (await api.createPackage({ name: 'vacio' })).id!;
    await api.openPackage(empty);
    const merged = await api.applyLibraryConfig('default', { package: empty, mode: 'merge' });
    expect(merged.conflicts).toEqual([]);
    expect(Object.keys((await api.getConfig(empty)).Providers)).toContain('OpenRouterBase');
    expect((await api.getConfig(empty)).DefaultProfile).toBe('Classifier');
  });

  it('las claves de otro equipo salen en «reenter»; con la contraseña bloqueada hay un aviso', async () => {
    const api = mount({ secrets: { unlocked: false, source: null, hasEncryptedSecrets: true } });
    await api.openPackage(PKG);
    const result = await api.applyLibraryConfig('otro-equipo', { package: PKG, mode: 'replace' });
    expect(result.reenter).toEqual(["Proveedor 'OpenRouterBase'"]);
    expect(result.warnings.join()).toMatch(/bloqueada/);
  });

  it('aplicar a un paquete de solo lectura es 423', async () => {
    const api = mount({ locked: ['classify-and-route'] });
    await api.openPackage(PKG);
    await expect(api.applyLibraryConfig('default', { package: PKG, mode: 'replace' })).rejects.toMatchObject({ status: 423 });
  });
});
