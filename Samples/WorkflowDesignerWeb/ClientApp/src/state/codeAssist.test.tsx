import { renderHook, waitFor } from '@testing-library/react';
import type { ReactNode } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { createMockApi } from '../api/mock';
import { MOCK_CODE_SNIPPETS } from '../api/mockCode';
import type { CodeCompletionResult } from '../shared/code';
import { ApiProvider } from './api';
import { sharedSnippets, useCSharpCompletion, useJsValidatorSnippets, useTemplateCompletion } from './codeAssist';

const header = '// args: FinalizeArgs\n//   Result: IStepResult — solo lectura';
const slot = { name: 'onFinalize', signature: 'Func<FinalizeArgs, Task>', returnType: 'Task', parameters: [{ type: 'FinalizeArgs', name: 'args' }], header };

describe('snippets de csharp/shared.cs', () => {
  it('un stub por slot (sin repetir) y los validadores del servidor, todos con la estructura de args y el nombre como hueco', () => {
    const out = sharedSnippets([slot, slot], MOCK_CODE_SNIPPETS.snippets);
    expect(out.map((o) => o.label)).toEqual(['validator', 'resultValidator', 'hook onFinalize']);
    const hook = out.find((o) => o.label === 'hook onFinalize')!;
    expect(hook.snippet!.startsWith(`${header}\n[Hook(`)).toBe(true);
    expect(hook.snippet).toContain('public static Task ${Nombre}(FinalizeArgs args)');
    const validator = out.find((o) => o.label === 'validator')!;
    expect(validator.snippet!.startsWith('// args: ValidateArgs\n//   Step: StepBase — solo lectura')).toBe(true);
    expect(validator.snippet).toContain('${Nombre}(ValidateArgs args)');
    expect(validator.info).toContain('As<T>()');
  });
});

describe('snippets de JavaScript', () => {
  it('sharedSnippets ignora los de JavaScript (no van a csharp/shared.cs); sin language son de C#', () => {
    const js = MOCK_CODE_SNIPPETS.snippets.filter((s) => s.language === 'javascript');
    expect(js.map((s) => s.name)).toEqual(['jsValidator', 'jsResultValidator']);
    const legacy = { name: 'old', kind: 'stepValidator' as const, description: 'Antiguo', header: '// h', code: 'Nombre()' };
    expect(sharedSnippets([], [...js, legacy]).map((o) => o.label)).toEqual(['validator']);
    expect(sharedSnippets([], js)).toEqual([]);
  });

  it('useJsValidatorSnippets devuelve solo los de JavaScript, con los miembros de args', async () => {
    const api = createMockApi({ latencyMs: 0 });
    const wrapper = ({ children }: { children: ReactNode }) => <ApiProvider api={api}>{children}</ApiProvider>;
    const { result } = renderHook(() => useJsValidatorSnippets(), { wrapper });
    await waitFor(() => expect(result.current.map((s) => s.name)).toEqual(['jsValidator', 'jsResultValidator']));
    expect(result.current[0]!.members!.map((m) => m.path)).toEqual(['args.result', 'args.step', 'args.step.name', 'args.vars']);
    expect(result.current[1]!.members!.map((m) => m.path)).toEqual(['args.result', 'args.vars']);
    expect(result.current[0]!.code).toContain('exports.Nombre = function (args) {\n  return true;\n};');
  });
});

describe('useCSharpCompletion', () => {
  it('pide al servidor con el paquete y el step, y deja lo estático si no hay símbolos', async () => {
    const api = createMockApi({ latencyMs: 0 });
    const spy = vi.spyOn(api, 'completeCode');
    const wrapper = ({ children }: { children: ReactNode }) => <ApiProvider api={api}>{children}</ApiProvider>;
    const { result } = renderHook(() => useCSharpCompletion('calc'), { wrapper });
    const list = (await result.current({ text: 'call.', pos: 5, explicit: false })) as CodeCompletionResult;
    expect(spy).toHaveBeenCalledWith({ language: 'csharp', text: 'call.', caret: 5, packageId: null, stepId: 'calc' }, undefined);
    expect(list.options.map((o) => o.label)).toContain('InputAs');
  });

  it('en shared.cs ofrece los snippets del servidor', async () => {
    const api = createMockApi({ latencyMs: 0 });
    const wrapper = ({ children }: { children: ReactNode }) => <ApiProvider api={api}>{children}</ApiProvider>;
    const { result } = renderHook(() => useCSharpCompletion(null), { wrapper });
    await waitFor(async () => {
      const list = (await result.current({ text: 'vali', pos: 4, explicit: true })) as CodeCompletionResult;
      expect(list.options.map((o) => o.label)).toContain('validator');
    });
  });

  it('sin proveedores: solo lo estático', async () => {
    const { result } = renderHook(() => useCSharpCompletion('x'));
    expect(((await result.current({ text: 'call.', pos: 5, explicit: false })) as CodeCompletionResult).options.map((o) => o.label)).toContain('Ok');
    const templates = renderHook(() => useTemplateCompletion(["context.set('tema', 1)"])).result.current;
    expect((templates({ text: '{{ context.', pos: 11, explicit: false }) as CodeCompletionResult).options.map((o) => o.label)).toEqual(['tema']);
  });
});
