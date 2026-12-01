// Autocompletado de C# completo: el servidor (Roslyn sobre la unidad del paquete) y, alrededor, lo estático (palabras clave, snippets,
// `call.`). Si el servidor contesta tras un punto, manda él (conoce el tipo real); si falla o no hay paquete, queda lo estático.
import type { CodeCompletion, CodeCompletionResult, CodeCompletionSource } from '../types';
import { csharpStaticSource, type CSharpStaticOptions } from './csharpStatic';

/** Respuesta del servidor (`POST /api/code/complete`). */
export interface RemoteCompletionList {
  from: number;
  to: number;
  items: { label: string; kind: string; detail?: string | null; boost?: number | null; info?: string | null }[];
  timedOut?: boolean;
}

export type RemoteComplete = (text: string, caret: number, signal?: AbortSignal) => Promise<RemoteCompletionList | null>;

export interface CSharpSourceOptions extends CSharpStaticOptions {
  /** Pide propuestas al servidor; ausente = solo lo estático. */
  remote?: RemoteComplete;
}

const isMemberAccess = (text: string, from: number) => /[.]\s*$/.test(text.slice(Math.max(0, from - 40), from)) || /\?\.\s*$/.test(text.slice(Math.max(0, from - 40), from));

export function csharpCompletionSource(options: CSharpSourceOptions = {}): CodeCompletionSource {
  const local = csharpStaticSource(options);
  return async (context) => {
    const fallback = (await local(context)) ?? null;
    if (!options.remote) return fallback;
    const word = /\w*$/.exec(context.text.slice(Math.max(0, context.pos - 80), context.pos))![0];
    const from = context.pos - word.length;
    const member = isMemberAccess(context.text, from);
    // Mientras se escribe, al servidor solo se le pregunta al empezar una palabra o tras un punto; con la palabra ya empezada sirve la lista.
    if (!member && word === '' && !context.explicit) return fallback;
    let remote: RemoteCompletionList | null = null;
    try {
      remote = await options.remote(context.text, context.pos, context.signal);
    } catch {
      remote = null;
    }
    if (!remote || remote.timedOut || remote.items.length === 0) return fallback;
    // `info`: el significado de un miembro de `args` (o el resumen de su documentación), en el panel junto a la lista.
    const symbols: CodeCompletion[] = remote.items.map((i) => ({ label: i.label, type: i.kind, detail: i.detail ?? undefined, info: i.info ?? undefined, boost: i.boost ?? 0 }));
    if (member) return { from: remote.from, to: remote.to, options: symbols, validFor: /^\w*$/ };
    const seen = new Set(symbols.map((s) => s.label));
    const merged: CodeCompletionResult = {
      from: remote.from,
      to: remote.to,
      options: [...symbols, ...(fallback?.options ?? []).filter((o) => !(o.type !== 'keyword' && seen.has(o.label)))],
      validFor: /^\w*$/,
    };
    return merged;
  };
}
