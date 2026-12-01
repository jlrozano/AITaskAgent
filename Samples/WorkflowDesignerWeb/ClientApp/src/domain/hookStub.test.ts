// Stub de hook de la unidad C# (forma del slot, nombre, inserción y búsqueda del método) y de una función JavaScript de una librería.
import { describe, expect, it } from 'vitest';
import type { HookSlotDto } from '../api/types';
import {
  buildJsStub,
  buildStub,
  exportsFunction,
  findHookLine,
  findJsFunctionLine,
  findJsSlotStub,
  findSlotStub,
  firstParameterType,
  importNamespaces,
  insertJsFunction,
  insertStub,
  isJsIdentifier,
  languageOfName,
  parseJsName,
  previewStub,
  renameJsFunction,
  renameMethod,
  shapeFromSignature,
  slotAccepts,
  stubBaseName,
  stubShape,
  suggestJsFunctionName,
  suggestMethodName,
  validatorStub,
} from './hookStub';

const around: HookSlotDto = { name: 'postProcess', signature: 'HookAround<PostProcessArgs, IStepResult>', description: 'Tras ejecutar.' };
const notify: HookSlotDto = { name: 'onFinalize', signature: 'Func<FinalizeArgs, Task>' };

describe('shapeFromSignature', () => {
  it('lee Func, Action y HookAround, también con tuplas y genéricos anidados', () => {
    expect(shapeFromSignature('Func<FinalizeArgs, Task>')).toEqual({ returnType: 'Task', parameters: [{ type: 'FinalizeArgs', name: 'args' }] });
    expect(shapeFromSignature('Action<EnrichActivityArgs>')).toEqual({ returnType: 'void', parameters: [{ type: 'EnrichActivityArgs', name: 'args' }] });
    expect(shapeFromSignature('HookAround<ParseResponseArgs, (IStepResult? Result, string? Error)>')).toEqual({
      returnType: 'Task<(IStepResult? Result, string? Error)>',
      parameters: [
        { type: 'ParseResponseArgs', name: 'args' },
        { type: 'Func<Task<(IStepResult? Result, string? Error)>>', name: 'next' },
      ],
    });
    expect(shapeFromSignature('Func<ToolLimitArgs, Task<ToolLimitDecision>>')?.returnType).toBe('Task<ToolLimitDecision>');
  });

  it('no inventa la forma de lo que no reconoce', () => {
    expect(shapeFromSignature('IStepValidator')).toBeNull();
    expect(shapeFromSignature('HookAround<A>')).toBeNull();
  });

  it('prefiere la forma estructurada del servidor al texto', () => {
    const shape = stubShape({ signature: 'Func<X, Task>', returnType: 'Task', parameters: [{ type: 'global::Y.X', name: 'args' }] });
    expect(shape?.parameters[0]?.type).toBe('global::Y.X');
  });
});

describe('suggestMethodName', () => {
  it('une el id del step y el slot, y lo hace identificador', () => {
    expect(suggestMethodName('Audit-1', 'postProcess', '')).toBe('Audit_1_PostProcess');
    expect(suggestMethodName('1x', 'onFinalize', '')).toBe('_1x_OnFinalize');
  });
  it('añade un sufijo si el nombre ya existe en la unidad', () => {
    const text = 'public static class Hooks { public static Task A_OnFinalize(FinalizeArgs a) => Task.CompletedTask; public static Task A_OnFinalize2(FinalizeArgs a) => Task.CompletedTask; }';
    expect(suggestMethodName('A', 'onFinalize', text)).toBe('A_OnFinalize3');
  });
});

describe('buildStub e insertStub', () => {
  it('la forma sin next (la del servidor desde 2026-10-23) no devuelve nada; la antigua con next delega; el resto lanza', () => {
    const after: HookSlotDto = { name: 'postProcess', signature: 'Func<PostProcessArgs, Task>', returnType: 'Task', parameters: [{ type: 'PostProcessArgs', name: 'args' }], description: 'Tras ejecutar.' };
    const a = buildStub(after, 'A_PostProcess', stubShape(after)!);
    expect(a).toContain('public static Task A_PostProcess(PostProcessArgs args)');
    expect(a).toContain('return Task.CompletedTask;');
    expect(a).not.toContain('next');
    expect(a.startsWith('[Hook(Description = "Slot «postProcess»: Tras ejecutar.")]')).toBe(true);
    expect(buildStub(around, 'B', stubShape(around)!)).toContain('return next();');
    expect(buildStub(notify, 'A_OnFinalize', stubShape(notify)!)).toContain('return Task.CompletedTask;');
    const request: HookSlotDto = { name: 'configureRequest', signature: 'Func<ConfigureRequestArgs, LlmRequest>' };
    expect(buildStub(request, 'R', stubShape(request)!)).toContain('throw new NotImplementedException();');
    const action: HookSlotDto = { name: 'enrichActivityBefore', signature: 'Action<EnrichActivityArgs>' };
    expect(buildStub(action, 'E', stubShape(action)!)).toContain('public static void E(EnrichActivityArgs args)\n{\n}');
  });

  it('un validador sale del snippet del servidor con su nombre', () => {
    expect(validatorStub('// args: ValidateArgs\n[Validator]\npublic static Task<(bool IsValid, string? Error)> Nombre(ValidateArgs args) { }', 'Mio')).toContain(' Mio(ValidateArgs args)');
  });

  it('un registrado encaja si su firma es una de las del slot (la sin next o la antigua)', () => {
    const slot = { signature: 'Func<PostProcessArgs, Task>', signatures: ['Func<PostProcessArgs, Task>', 'HookAround<PostProcessArgs, IStepResult>'] };
    const same = (a: string, b: string) => a === b;
    expect(slotAccepts(slot, 'HookAround<PostProcessArgs, IStepResult>', same)).toBe(true);
    expect(slotAccepts(slot, 'Func<PostProcessArgs, Task>', same)).toBe(true);
    expect(slotAccepts(slot, 'Func<FinalizeArgs, Task>', same)).toBe(false);
    expect(slotAccepts({ signature: 'Func<FinalizeArgs, Task>' }, 'Func<FinalizeArgs, Task>', same)).toBe(true);
  });

  it('la cabecera de parámetros del servidor va delante del atributo, y el método se sigue encontrando por su línea', () => {
    const header = '// Parámetros:\n//   args (FinalizeArgs): resultado final.\n//     Result (IStepResult, solo lectura): el resultado.';
    const stub = buildStub({ ...notify, header }, 'A_OnFinalize', stubShape(notify)!);
    expect(stub.startsWith(`${header}\n[Hook(`)).toBe(true);
    const result = insertStub('', stub, 'A_OnFinalize');
    expect(result.text).toContain('    // Parámetros:\n    //   args (FinalizeArgs)');
    expect(result.text.split('\n')[result.line - 1]).toContain('public static Task A_OnFinalize(FinalizeArgs args)');
    expect(findHookLine(result.text, 'Hooks.A_OnFinalize')).toBe(result.line - 1);
  });

  it('sin clase Hooks crea una al final y devuelve el nombre registrado y la línea', () => {
    const stub = buildStub(notify, 'A_OnFinalize', stubShape(notify)!);
    const result = insertStub('public static class Utils { }\n', stub, 'A_OnFinalize');
    expect(result.hookName).toBe('Hooks.A_OnFinalize');
    expect(result.text).toContain('public static class Hooks\n{\n    [Hook(');
    expect(result.text.split('\n')[result.line - 1]).toContain('public static Task A_OnFinalize(FinalizeArgs args)');
  });

  it('con una clase Hooks la ampliada recibe el método antes de su llave final, aunque haya llaves en cadenas', () => {
    const unit = 'public static class Hooks\n{\n    public static string Brace = "}";\n    // }\n}\n\npublic static class Other { }\n';
    const result = insertStub(unit, buildStub(notify, 'B', stubShape(notify)!), 'B');
    expect(result.hookName).toBe('Hooks.B');
    expect(result.text.indexOf('public static Task B(')).toBeLessThan(result.text.indexOf('class Other'));
    expect(result.text.match(/class Hooks/g)).toHaveLength(1);
  });

  it('conserva los saltos de línea CRLF de la unidad', () => {
    const result = insertStub('public static class X { }\r\n', buildStub(notify, 'C', stubShape(notify)!), 'C');
    expect(result.text).not.toMatch(/[^\r]\n/);
  });
});

describe('using de los tipos cualificados', () => {
  const toolLimit: HookSlotDto = {
    name: 'onToolLimit',
    signature: 'Func<ToolLimitArgs, Task<ToolLimitDecision>>',
    returnType: 'Task<global::AITaskAgent.LLM.Steps.ToolLimitDecision>',
    parameters: [{ type: 'global::AITaskAgent.LLM.Steps.ToolLimitArgs', name: 'args' }],
  };

  it('importNamespaces deja el nombre simple y da los espacios de nombres sin repetir', () => {
    const { stub, namespaces } = importNamespaces(buildStub(toolLimit, 'A_OnToolLimit', stubShape(toolLimit)!));
    expect(stub).toContain('public static Task<ToolLimitDecision> A_OnToolLimit(ToolLimitArgs args)');
    expect(namespaces).toEqual(['AITaskAgent.LLM.Steps']);
  });

  it('insertStub añade el using tras los del principio y no lo repite si ya está', () => {
    const stub = buildStub(toolLimit, 'A_OnToolLimit', stubShape(toolLimit)!);
    const result = insertStub('// unidad\nusing System.Text;\n\npublic static class Hooks\n{\n}\n', stub, 'A_OnToolLimit');
    expect(result.text.startsWith('// unidad\nusing System.Text;\nusing AITaskAgent.LLM.Steps;\n\npublic static class Hooks')).toBe(true);
    expect(result.text).not.toContain('global::');
    expect(result.text.split('\n')[result.line - 1]).toContain('A_OnToolLimit(ToolLimitArgs args)');

    const again = insertStub(result.text, buildStub(toolLimit, 'B', stubShape(toolLimit)!), 'B');
    expect(again.text.match(/using AITaskAgent\.LLM\.Steps;/g)).toHaveLength(1);
  });

  it('en una unidad vacía el using va arriba; la vista previa lo enseña solo si falta', () => {
    const stub = buildStub(toolLimit, 'C', stubShape(toolLimit)!);
    expect(insertStub('', stub, 'C').text.startsWith('using AITaskAgent.LLM.Steps;\n\npublic static class Hooks')).toBe(true);
    expect(previewStub('', stub).startsWith('using AITaskAgent.LLM.Steps;\n')).toBe(true);
    expect(previewStub('using AITaskAgent.LLM.Steps;\n', stub).startsWith('[Hook(')).toBe(true);
  });
});

describe('findHookLine', () => {
  const unit = 'public static class Hooks\n{\n    [Hook]\n    public static Task A(FinalizeArgs args) => Task.CompletedTask;\n}\n';
  it('da la línea del atributo del método del hook', () => {
    expect(findHookLine(unit, 'Hooks.A')).toBe(3);
  });
  it('null si no está', () => {
    expect(findHookLine(unit, 'Hooks.Z')).toBeNull();
  });
});

describe('JavaScript', () => {
  const header = '// args\n//   result: JSON — lectura/escritura\n//   vars: objeto — lectura/escritura';

  it('el lenguaje lo dice el nombre y js:<librería>.<función> se parte por el último punto', () => {
    expect(languageOfName('js:pedidos.total')).toBe('javascript');
    expect(languageOfName('Hooks.Total')).toBe('csharp');
    expect(languageOfName(undefined)).toBe('csharp');
    expect(parseJsName('js:mi.lib.total')).toEqual({ library: 'mi.lib', fn: 'total' });
    expect(parseJsName('js:sinpunto')).toBeNull();
    expect(parseJsName('Hooks.X')).toBeNull();
  });

  it('el stub de un hook no devuelve nada y el de un validador devuelve true, los dos tras la estructura de args', () => {
    expect(buildJsStub(header, 'sello', false)).toBe(`${header}\nexports.sello = function (args) {\n};`);
    expect(buildJsStub(header, 'valido', true)).toBe(`${header}\nexports.valido = function (args) {\n  return true;\n};`);
  });

  it('se añade al final de la librería y se encuentra su línea', () => {
    const library = '// Biblioteca\nexports.a = function () {};\n';
    const { text, line } = insertJsFunction(library, buildJsStub(header, 'sello', false), 'sello');
    expect(text.startsWith(library.trimEnd() + '\n\n// args')).toBe(true);
    expect(text.split('\n')[line - 1]).toBe('exports.sello = function (args) {');
    expect(findJsFunctionLine(text, 'sello')).toBe(line);
    expect(findJsFunctionLine(text, 'nada')).toBeNull();
    expect(insertJsFunction('', 'exports.x = 1;', 'x').text).toBe('exports.x = 1;\n');
  });

  it('el nombre sugerido es un identificador único en la librería', () => {
    expect(suggestJsFunctionName('Pedido-1', 'postProcess', '')).toBe('Pedido_1_postProcess');
    expect(suggestJsFunctionName('a', 'onFinalize', 'exports.a_onFinalize = function () {};')).toBe('a_onFinalize2');
    expect(exportsFunction('module.exports.f = function () {};', 'f')).toBe(true);
    expect(isJsIdentifier('$ok_1')).toBe(true);
    expect(isJsIdentifier('1mal')).toBe(false);
  });
});

describe('stub editable desde el principio (2026-10-24)', () => {
  const unit = 'public static class Hooks\n{\n    [Validator]\n    public static Task<(bool IsValid, string? Error)> calc_Validator(ValidateArgs args) => Task.FromResult<(bool IsValid, string? Error)>((true, null));\n\n    [Hook]\n    public static Task calc_PostProcess2(global::AITaskAgent.Core.Hooks.PostProcessArgs args) => Task.CompletedTask;\n}\n';

  it('renameMethod cambia solo la declaración, también con un retorno en tupla; null si ya no está', () => {
    const renamed = renameMethod(unit, 'calc_Validator', 'Comprueba')!;
    expect(renamed).toContain('Task<(bool IsValid, string? Error)> Comprueba(ValidateArgs args)');
    expect(renamed).not.toContain('calc_Validator');
    expect(renameMethod(unit, 'Otro', 'X')).toBeNull();
    // Un nombre que solo aparece en un comentario o en una llamada no se toca.
    expect(renameMethod('// calc_X(args)\nFoo.calc_X(a);', 'calc_X', 'Y')).toBeNull();
  });

  it('renameJsFunction cambia exports.<viejo> y nada más', () => {
    const lib = 'exports.a = function () { return a2(); };\nexports.a2 = 1;\n';
    expect(renameJsFunction(lib, 'a', 'b')).toBe('exports.b = function () { return a2(); };\nexports.a2 = 1;\n');
    expect(renameJsFunction(lib, 'zz', 'b')).toBeNull();
  });

  it('findSlotStub encuentra el stub del slot por la base del nombre y el tipo de args (con o sin sufijo ni global::)', () => {
    expect(findSlotStub(unit, stubBaseName('calc', 'postProcess', 'csharp'), 'PostProcessArgs')).toBe('calc_PostProcess2');
    expect(findSlotStub(unit, stubBaseName('calc', 'validator', 'csharp'), 'ValidateArgs')).toBe('calc_Validator');
    expect(findSlotStub(unit, 'calc_PostProcess', 'FinalizeArgs')).toBeNull();
    expect(findSlotStub(unit, 'otro_PostProcess', 'PostProcessArgs')).toBeNull();
  });

  it('firstParameterType lee el tipo corto de los parámetros del slot o del snippet', () => {
    expect(firstParameterType([{ type: 'global::AITaskAgent.LLM.Steps.ToolLimitArgs' }])).toBe('ToolLimitArgs');
    expect(firstParameterType(undefined, 'public static Task<(bool, string?)> Nombre(ResultValidateArgs args)')).toBe('ResultValidateArgs');
    expect(firstParameterType(undefined)).toBeNull();
  });

  it('findJsSlotStub busca exports.<base><n> en las librerías', () => {
    const libraries = [
      { name: 'util', text: 'exports.otra = 1;' },
      { name: 'hooks', text: 'exports.calc_postProcess3 = function (args) {};' },
    ];
    expect(findJsSlotStub(libraries, stubBaseName('calc', 'postProcess', 'javascript'))).toEqual({ library: 'hooks', fn: 'calc_postProcess3' });
    expect(findJsSlotStub(libraries, 'calc_onFinalize')).toBeNull();
  });
});
