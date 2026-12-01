import { describe, expect, it } from 'vitest';
import type { StepNodeDto } from '../api/types';
import { carryCode, changeCodeLanguage, codeLanguageOf } from './codeLanguage';
import { updateStep } from './graphEdits';

const script: StepNodeDto = {
  id: 'calc',
  type: 'ScriptStep',
  properties: { script: 'const x = input.a;\n\nreturn { x };', uses: ['util'], maxRetries: 2 },
  hooks: { onFinalize: 'Hooks.End' },
  validators: ['V.Check'],
  outputSchema: 'Out',
};
const csharpParameters = { type: 'object' as const, properties: { code: { type: 'string' as const }, maxRetries: { type: 'integer' as const } } };

describe('lenguaje de un step de código', () => {
  it('el lenguaje es el tipo del step', () => {
    expect(codeLanguageOf({ type: 'ScriptStep' })).toBe('javascript');
    expect(codeLanguageOf({ type: 'CSharpStep' })).toBe('csharp');
    expect(codeLanguageOf({ type: 'LlmStep' })).toBeNull();
  });

  it('el código anterior queda comentado bajo un cuerpo mínimo; sin código, solo el cuerpo', () => {
    expect(carryCode('', 'javascript', 'csharp')).toBe('return call.Ok(call.Input.Value);');
    const carried = carryCode('a();\n\nb();\n', 'javascript', 'csharp');
    expect(carried.split('\n')).toEqual(['return call.Ok(call.Input.Value);', '', '// Código JavaScript anterior (reescríbelo en C#):', '// a();', '//', '// b();', '']);
  });

  it('ScriptStep → CSharpStep: un parche cambia tipo y propiedad del código, quita lo que C# no tiene y conserva hooks, validadores y schemas', () => {
    const change = changeCodeLanguage(script, 'csharp', csharpParameters)!;
    expect(change.dropped).toEqual(['uses']);
    const next = updateStep({ name: 'w', steps: [script] }, 'calc', change.patch).steps[0]!;
    expect(next.type).toBe('CSharpStep');
    expect(Object.keys(next.properties).sort()).toEqual(['code', 'maxRetries']);
    expect(next.properties.code).toContain('// return { x };');
    expect(next.hooks).toEqual({ onFinalize: 'Hooks.End' });
    expect(next.validators).toEqual(['V.Check']);
    expect(next.outputSchema).toBe('Out');
  });

  it('al mismo lenguaje o en un step que no es de código no hay cambio', () => {
    expect(changeCodeLanguage(script, 'javascript', undefined)).toBeNull();
    expect(changeCodeLanguage({ id: 'x', type: 'LlmStep', properties: {} }, 'csharp', undefined)).toBeNull();
  });
});
