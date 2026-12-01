// Ayudas de los editores de código que dependen del estado de la aplicación: autocompletado de C# con Roslyn sobre la unidad del paquete
// abierto (`POST /code/complete`), snippets de validadores y stubs de hooks con su cabecera de parámetros (`GET /code/snippets` y
// `hookSlots[].header` del catálogo: una sola fuente, el servidor; los de JavaScript van al editor de librerías JS), y las variables de las plantillas `{{ }}` que el workflow usa.
// Todo es opcional: sin proveedores (tests aislados) queda el autocompletado estático.
import { useEffect, useMemo, useState } from 'react';
import type { CodeSnippetDto, HookSlotDto, WorkflowDocumentDto } from '../api/types';
import type { WorkflowApi } from '../api/client';
import { allSteps } from '../domain/documentTree';
import { buildStub, stubShape } from '../domain/hookStub';
import { contextKeysIn, csharpCompletionSource, templateCompletionSource, type CodeCompletion, type CodeCompletionSource, type RemoteComplete } from '../shared/code';
import { useApiOptional } from './api';
import { useCatalogOptional } from './catalog';
import { usePackagesOptional } from './packages';
import { useWorkflowOptional } from './workflow';

// Los snippets no cambian mientras corre el backend: una petición por cliente de API.
const snippetCache = new WeakMap<WorkflowApi, Promise<CodeSnippetDto[]>>();

/** Los snippets del servidor (validadores C# y JavaScript), pedidos una vez por cliente de API. */
export function useCodeSnippets(): CodeSnippetDto[] {
  const api = useApiOptional();
  const [snippets, setSnippets] = useState<CodeSnippetDto[]>([]);
  useEffect(() => {
    if (!api) return;
    let alive = true;
    let pending = snippetCache.get(api);
    if (!pending) {
      pending = api.getCodeSnippets().then(
        (body) => body.snippets,
        () => [],
      );
      snippetCache.set(api, pending);
    }
    void pending.then((list) => alive && setSnippets(list));
    return () => {
      alive = false;
    };
  }, [api]);
  return snippets;
}

/** Snippet de CodeMirror de un método llamado `Nombre`: el nombre queda como hueco (CodeMirror solo interpreta `${…}` y `#{…}`). */
const asSnippet = (code: string) => code.replace(/\bNombre\b/, '${Nombre}');

/** Un servidor antiguo no manda `language`: sus snippets son de C#. */
const isCSharpSnippet = (s: CodeSnippetDto) => (s.language ?? 'csharp') === 'csharp';

/** Los snippets de validadores JavaScript (`jsValidator`, `jsResultValidator`) con los miembros de `args`, para el editor de librerías JS. */
export function useJsValidatorSnippets(): CodeSnippetDto[] {
  const snippets = useCodeSnippets();
  return useMemo(() => snippets.filter((s) => s.language === 'javascript'), [snippets]);
}

/** Stubs de hooks (uno por slot conocido del catálogo) y métodos de validadores, para escribir en `csharp/shared.cs`. */
export function sharedSnippets(slots: readonly HookSlotDto[], snippets: readonly CodeSnippetDto[]): CodeCompletion[] {
  const seen = new Set<string>();
  const hooks: CodeCompletion[] = [];
  for (const slot of slots) {
    if (seen.has(slot.name)) continue;
    const shape = stubShape(slot);
    if (!shape) continue;
    seen.add(slot.name);
    hooks.push({
      label: `hook ${slot.name}`,
      type: 'function',
      detail: slot.signature,
      info: [slot.description, slot.header].filter(Boolean).join('\n\n') || undefined,
      snippet: asSnippet(buildStub(slot, 'Nombre', shape)),
      boost: -1,
    });
  }
  // Los snippets de JavaScript (validadores `js:`) son de las librerías JS, no de `csharp/shared.cs`.
  const validators: CodeCompletion[] = snippets.filter(isCSharpSnippet).map((s) => ({
    label: s.kind === 'resultValidator' ? 'resultValidator' : s.kind === 'stepValidator' ? 'validator' : s.name,
    type: 'function',
    detail: s.description,
    info: s.header,
    snippet: asSnippet(s.code),
    boost: -1,
  }));
  return [...validators, ...hooks];
}

/**
 * Autocompletado de C#: estático siempre; con un paquete abierto, Roslyn sobre su unidad. `stepId` = cuerpo de ese CSharpStep (con `call`);
 * null = `csharp/shared.cs` (con los snippets de hooks y validadores).
 */
export function useCSharpCompletion(stepId: string | null): CodeCompletionSource {
  const api = useApiOptional();
  const packages = usePackagesOptional();
  const catalog = useCatalogOptional();
  const snippets = useCodeSnippets();
  const packageId = packages?.current?.id ?? null;
  const steps = catalog?.steps;
  return useMemo(() => {
    const remote: RemoteComplete | undefined = api
      ? async (text, caret, signal) => api.completeCode({ language: 'csharp', text, caret, packageId, stepId }, signal)
      : undefined;
    const slots = (steps ?? []).flatMap((s) => s.hookSlots ?? []);
    return csharpCompletionSource({ stepBody: stepId !== null, remote, snippets: stepId === null ? sharedSnippets(slots, snippets) : [] });
  }, [api, packageId, stepId, steps, snippets]);
}

/** Textos del documento donde se leen o escriben variables del contexto (scripts, código C#, prompts en línea). */
function documentTexts(document: WorkflowDocumentDto | null | undefined): string[] {
  if (!document) return [];
  const texts: string[] = [];
  for (const { step } of allSteps(document)) for (const value of Object.values(step.properties ?? {})) if (typeof value === 'string') texts.push(value);
  return texts;
}

/** Autocompletado de plantillas `{{ input… }}` / `{{ context… }}` con las variables del contexto que usa el workflow abierto. */
export function useTemplateCompletion(extraTexts: readonly string[] = []): CodeCompletionSource {
  const workflow = useWorkflowOptional();
  const document = workflow?.document;
  const extra = extraTexts.join('\u0000');
  return useMemo(() => templateCompletionSource({ contextKeys: contextKeysIn([...documentTexts(document), ...(extra ? extra.split('\u0000') : [])]) }), [document, extra]);
}
