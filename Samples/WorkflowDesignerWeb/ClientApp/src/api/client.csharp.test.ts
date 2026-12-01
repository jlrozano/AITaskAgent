import { describe, expect, it, vi } from 'vitest';
import { createHttpApi } from './client';
import { createMockApi } from './mock';
import { csharpOf, mockPackageId, responseTypesOf, unitHooksOf } from './mockPackages';
import type { WorkflowDocumentDto } from './types';

const ID = 'a'.repeat(32);

describe('C# del paquete: rutas del cliente HTTP', () => {
  it('lee y escribe csharp/shared.cs del paquete', async () => {
    const calls: { url: string; init: RequestInit }[] = [];
    const fetchImpl = vi.fn(async (url: string, init: RequestInit) => {
      calls.push({ url, init });
      return init.method === 'PUT' ? new Response(null, { status: 204 }) : new Response(JSON.stringify({ text: 'class A {}' }), { status: 200 });
    });
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);

    await expect(api.getSharedCSharp(ID)).resolves.toEqual({ text: 'class A {}' });
    await api.saveSharedCSharp(ID, 'class B {}');

    expect(calls[0]!.url).toBe(`/api/packages/${ID}/csharp/shared`);
    expect(calls[1]!.url).toBe(`/api/packages/${ID}/csharp/shared`);
    expect(calls[1]!.init.method).toBe('PUT');
    expect(JSON.parse(calls[1]!.init.body as string)).toEqual({ text: 'class B {}' });
  });

  it('pide los hooks del paquete con sus diagnósticos', async () => {
    const body = { hooks: [{ name: 'A.B', kind: 'stepValidator', signature: 'Func<X>', source: 'unit:p' }], diagnostics: [{ message: 'CS1002', file: 'csharp/shared.cs', line: 3 }] };
    const fetchImpl = vi.fn(async () => new Response(JSON.stringify(body), { status: 200 }));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);

    await expect(api.getPackageHooks(ID)).resolves.toEqual(body);
    expect(fetchImpl).toHaveBeenCalledWith(`/api/packages/${ID}/hooks`, expect.objectContaining({ method: 'GET' }));
  });
});

describe('C# del paquete: API simulada', () => {
  const document: WorkflowDocumentDto = {
    name: 'd',
    steps: [{ id: 'outer', type: 'GroupStep', properties: {}, containers: { steps: [{ id: 'go', type: 'CSharpStep', properties: { code: 'return call.Ok(1);\n' } }] } }],
  };

  it('el catálogo simulado trae CSharpStep en su categoría con la pista de editor', async () => {
    const catalog = await createMockApi({ latencyMs: 0, eventDelayMs: 0 }).getCatalog();
    const step = catalog.steps.find((s) => s.tag === 'CSharpStep')!;
    expect(step.category).toBe('csharp');
    expect((step.parameters.properties as Record<string, { 'x-editor'?: string }>).code!['x-editor']).toBe('code:csharp');
  });

  it('guarda y borra el fichero compartido, también en el zip', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const id = mockPackageId('classify-and-route');
    await api.openPackage(id);

    expect(await api.getSharedCSharp(id)).toEqual({ text: null });
    await api.saveSharedCSharp(id, 'public static class A { }');
    expect(await api.getSharedCSharp(id)).toEqual({ text: 'public static class A { }' });
    await api.saveSharedCSharp(id, '');
    expect(await api.getSharedCSharp(id)).toEqual({ text: null });
  });

  it('la confianza enseña el código de cada step y el fichero compartido con su hash, y cambia con el código', () => {
    const one = csharpOf(document, 'class A { }')!;
    expect(one.steps).toEqual([expect.objectContaining({ stepId: 'go', code: 'return call.Ok(1);\n', lineCount: 1 })]);
    expect(one.shared).toEqual(expect.objectContaining({ code: 'class A { }', lineCount: 1 }));
    expect(one.steps[0]!.sha256).toHaveLength(64);

    expect(csharpOf({ name: 'x', steps: [] }, undefined)).toBeUndefined();
    expect(csharpOf({ name: 'x', steps: [] }, '   ')).toBeUndefined();
    const other = csharpOf(document, 'class B { }')!;
    expect(other.shared!.sha256).not.toBe(one.shared!.sha256);
  });

  it('los hooks de la unidad se leen de los atributos del fichero compartido', () => {
    const hooks = unitHooksOf(
      'public static class Checks\n{\n[Validator]\npublic static Task<(bool, string?)> NotEmpty(ValidateArgs a) => null!;\n}\npublic class Other\n{\n  [Hook] public static Task Done(FinalizeArgs a) => null!;\n  public static int Plain() => 1;\n}',
      'pkg',
    );
    expect(hooks.map((h) => [h.name, h.kind, h.source])).toEqual([
      ['Checks.NotEmpty', 'stepValidator', 'unit:pkg'],
      ['Other.Done', 'hook', 'unit:pkg'],
    ]);
  });

  it('los tipos de respuesta [ResponseType] de la unidad son schemas con el nombre dado o el de la clase', async () => {
    const text = ['[ResponseType("Saludo")]', 'public sealed class SaludoDto { }', '[ResponseType]', 'public class Hallazgo { }', 'public class Otra { }'].join('\n');
    expect(responseTypesOf(text)).toEqual(['Saludo', 'Hallazgo']);
    expect(responseTypesOf(undefined)).toEqual([]);

    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const id = mockPackageId('classify-and-route');
    await api.openPackage(id);
    await api.saveSharedCSharp(id, text);
    expect((await api.getPackageHooks(id)).responseTypes).toEqual(['Saludo', 'Hallazgo']);
  });

  it('getPackageHooks suma los hooks de la unidad a los del servidor', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const id = mockPackageId('classify-and-route');
    await api.openPackage(id);
    const before = await api.getPackageHooks(id);
    await api.saveSharedCSharp(id, 'public static class Checks\n{\n  [ResultValidator]\n  public static Task<(bool, string?)> Shape(ResultValidateArgs a) => null!;\n}');

    const after = await api.getPackageHooks(id);

    expect(after.hooks.length).toBe(before.hooks.length + 1);
    expect(after.hooks.find((h) => h.name === 'Checks.Shape')).toEqual(expect.objectContaining({ kind: 'resultValidator', source: 'unit:classify-and-route' }));
    expect(after.diagnostics).toEqual([]);
  });
});

describe('«Comprobar» (POST /packages/{id}/code/check, 2026-10-24)', () => {
  it('el cliente HTTP manda el texto sin guardar y devuelve el resultado tal cual', async () => {
    const calls: { url: string; init: RequestInit }[] = [];
    const fetchImpl = vi.fn(async (url: string, init: RequestInit) => {
      calls.push({ url, init });
      return new Response(JSON.stringify({ ok: false, diagnostics: [{ severity: 'error', message: 'CS0103: x', line: 2, column: 5, code: 'CS0103' }] }), { status: 200 });
    });
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);

    const result = await api.checkCode(ID, { language: 'csharp', text: 'class A { }' });

    expect(result).toEqual({ ok: false, diagnostics: [{ severity: 'error', message: 'CS0103: x', line: 2, column: 5, code: 'CS0103' }] });
    expect(calls[0]!.url).toBe(`/api/packages/${ID}/code/check`);
    expect(calls[0]!.init.method).toBe('POST');
    expect(JSON.parse(String(calls[0]!.init.body))).toEqual({ language: 'csharp', text: 'class A { }' });
  });

  it('el simulador exige el paquete abierto, no escribe nada y lista las funciones de una librería', async () => {
    const api = createMockApi({ latencyMs: 0 });
    const id = mockPackageId('classify-and-route');
    await expect(api.checkCode(id, { language: 'csharp', text: 'x' })).rejects.toMatchObject({ status: 404 });
    await api.openPackage(id);

    expect(await api.checkCode(id, { language: 'csharp', text: 'class A {\n  int B => nope;\n}' })).toEqual({
      ok: false,
      diagnostics: [{ severity: 'error', message: "CS0103: El nombre 'nope' no existe en el contexto actual", line: 2, column: 12, code: 'CS0103' }],
    });
    expect(await api.checkCode(id, { language: 'javascript', library: 'l', function: 'b', text: 'exports.b = function () {};\nexports.a = 1;' })).toEqual({ ok: true, diagnostics: [], exports: ['a', 'b'] });
    expect((await api.checkCode(id, { language: 'javascript', library: 'l', function: 'z', text: 'exports.b = 1;' })).diagnostics![0]!.code).toBe('js_function');
    expect((await api.getSharedCSharp(id)).text).toBeNull();
    expect((await api.getPackageScripts(id)).libraries).toEqual([]);
  });
});
