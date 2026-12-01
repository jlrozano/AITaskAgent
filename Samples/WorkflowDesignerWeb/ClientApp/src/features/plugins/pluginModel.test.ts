// Reglas puras de los plugins: validación de id y versión, textos del cargador, orden de la lista, aprobación en dos pasos y selección de .nupkg.
import { describe, expect, it } from 'vitest';
import { ApiError } from '../../api/client';
import type { PluginDto, TrustRequestDto } from '../../api/types';
import {
  approvalRequest,
  describeHookKind,
  describeProblemCode,
  describeSkipReason,
  MAX_NUPKG_FILES,
  pendingFor,
  pickNupkgs,
  problemLine,
  shortHash,
  sortPlugins,
  uploadErrorText,
  validatePluginId,
  validatePluginVersion,
} from './pluginModel';

const plugin = (extra: Partial<PluginDto>): PluginDto => ({
  id: 'P',
  version: '1.0.0',
  origin: 'nuget',
  state: 'loaded',
  steps: [],
  tools: [],
  hooks: [],
  responseTypes: [],
  hasTemplates: false,
  rootSections: [],
  warnings: [],
  notes: [],
  ...extra,
});

const request = (extra: Partial<TrustRequestDto>): TrustRequestDto => ({
  id: 'P',
  version: '1.0.0',
  sha512: 'sha512-AAA',
  closure: 'sha256-bbb',
  dependencies: [],
  assemblies: [],
  kind: 'install',
  askedAtUtc: '2026-10-21T10:00:00Z',
  origin: 'nuget',
  ...extra,
});

describe('validación de id y versión', () => {
  it('el id: vacío solo es error al enviar; letras, números, «.», «_» y «-»', () => {
    expect(validatePluginId('', true)).toBeNull();
    expect(validatePluginId('')).toMatch(/Escribe el id/);
    expect(validatePluginId('Acme.Steps_2-x')).toBeNull();
    expect(validatePluginId('-mal')).toMatch(/no es un id de NuGet válido/);
    expect(validatePluginId('a'.repeat(129))).toMatch(/máx\. 128/);
  });

  it('la versión: exacta o rango; nunca flotante', () => {
    expect(validatePluginVersion('', true)).toBeNull();
    expect(validatePluginVersion('')).toMatch(/Hace falta una versión/);
    expect(validatePluginVersion('1.2.0')).toBeNull();
    expect(validatePluginVersion('[1.0,2.0)')).toBeNull();
    expect(validatePluginVersion('1.*')).toMatch(/es flotante/);
  });
});

describe('textos del cargador', () => {
  it('traduce los códigos conocidos; un nuget-* desconocido y un código nuevo se muestran tal cual', () => {
    expect(describeProblemCode('collision')).toMatch(/Choca con otro dueño/);
    expect(describeProblemCode('nuget-not-found')).toMatch(/no está en ningún origen: configura un origen NuGet/);
    expect(describeProblemCode('nuget-raro')).toBe('Error de NuGet (nuget-raro)');
    expect(describeProblemCode('algo-nuevo')).toBe('algo-nuevo');
    expect(describeSkipReason('not-public')).toBe('no es público');
    expect(describeSkipReason('otra')).toBe('otra');
  });

  it('el tipo de hook acepta el del plugin y el del escáner', () => {
    expect(describeHookKind('hook')).toBe('Hook');
    expect(describeHookKind('Hook')).toBe('Hook');
    expect(describeHookKind('validator')).toBe('Validador de paso');
    expect(describeHookKind('StepValidator')).toBe('Validador de paso');
    expect(describeHookKind('resultValidator')).toBe('Validador de resultado');
    expect(describeHookKind('ResultValidator')).toBe('Validador de resultado');
  });

  it('recorta el hash y compone la línea de un problema con su dueño', () => {
    expect(shortHash('sha512-0123456789abcdefXYZ')).toBe('sha512-0123456789ab…');
    expect(problemLine({ id: 'Acme', version: '1.0.0', code: 'collision', message: 'x' })).toBe('Acme 1.0.0: Choca con otro dueño de un paso, hook o tipo de respuesta: no se carga entero — x');
    expect(problemLine({ id: null, code: 'store-corrupt', message: '' })).toBe('El registro de plugins estaba dañado (se guardó una copia al lado)');
  });
});

describe('lista y aprobación', () => {
  it('lo que pide algo al usuario va primero; dentro de cada grupo, por id', () => {
    const sorted = sortPlugins([
      plugin({ id: 'B', state: 'loaded' }),
      plugin({ id: 'A', state: 'loaded' }),
      plugin({ id: 'R', state: 'restart-required' }),
      plugin({ id: 'Z', state: 'error' }),
      plugin({ id: 'C', state: 'pending-trust' }),
    ]);
    expect(sorted.map((p) => p.id)).toEqual(['C', 'Z', 'R', 'A', 'B']);
  });

  it('empareja un plugin con su petición: NuGet por id y versión, carpeta por su ruta', () => {
    const nuget = request({ id: 'acme', version: '1.0.0' });
    const folder = request({ origin: 'folder', folder: 'C:\\p\\X', id: 'X' });
    expect(pendingFor(plugin({ id: 'Acme', version: '1.0.0' }), [folder, nuget])).toBe(nuget);
    expect(pendingFor(plugin({ id: 'Acme', version: '2.0.0' }), [nuget])).toBeUndefined();
    expect(pendingFor(plugin({ id: 'X', origin: 'folder', folder: 'C:\\p\\X' }), [nuget, folder])).toBe(folder);
    expect(pendingFor(plugin({ id: 'X', origin: 'folder', folder: 'C:\\otra' }), [folder])).toBeUndefined();
  });

  it('el segundo paso aprueba lo mostrado: NuGet con hash y cierre; carpeta con el hash del árbol y su ruta (sin cierre)', () => {
    expect(approvalRequest(request({}))).toEqual({ origin: 'nuget', id: 'P', version: '1.0.0', approvedSha512: 'sha512-AAA', approvedClosure: 'sha256-bbb' });
    expect(approvalRequest(request({ origin: 'folder', folder: 'C:\\p\\P' }))).toEqual({ origin: 'folder', folder: 'C:\\p\\P', id: 'P', approvedSha512: 'sha512-AAA' });
  });
});

describe('subir .nupkg', () => {
  const file = (name: string) => new File(['x'], name);

  it('solo los .nupkg (sin mirar mayúsculas), ordenados por nombre; cuenta lo ignorado', () => {
    const picked = pickNupkgs([file('b.NUPKG'), file('LEEME.txt'), file('a.nupkg'), file('c.snupkg')]);
    expect(picked.files.map((f) => f.name)).toEqual(['a.nupkg', 'b.NUPKG']);
    expect(picked.ignored).toBe(2);
    expect(picked.tooMany).toBe(false);
  });

  it(`más de ${MAX_NUPKG_FILES} es demasiado: no se sube ninguno`, () => {
    expect(pickNupkgs(Array.from({ length: MAX_NUPKG_FILES }, (_, i) => file(`p${i}.nupkg`))).tooMany).toBe(false);
    expect(pickNupkgs(Array.from({ length: MAX_NUPKG_FILES + 1 }, (_, i) => file(`p${i}.nupkg`))).tooMany).toBe(true);
  });

  it('el motivo de un fallo de subida según el código y el estado', () => {
    expect(uploadErrorText(new ApiError(400, 'no nuspec', [], { code: 'invalid_nupkg' }))).toBe('No es un .nupkg válido: no nuspec');
    expect(uploadErrorText(new ApiError(409, 'x', [], { code: 'package_conflict' }))).toMatch(/otro contenido/);
    expect(uploadErrorText(new ApiError(413, 'x'))).toMatch(/tope de tamaño/);
    expect(uploadErrorText(new ApiError(415, 'x'))).toMatch(/no aceptó el tipo/);
    expect(uploadErrorText(new ApiError(500, 'boom'))).toBe('boom');
    expect(uploadErrorText(new Error('red'))).toBe('red');
  });
});
