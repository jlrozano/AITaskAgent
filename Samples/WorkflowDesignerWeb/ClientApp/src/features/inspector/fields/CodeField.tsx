import { useMemo } from 'react';
import { CodeEditor, scriptCompletionSource, toCodeLanguage, type CodeCompletionSource } from '../../../shared/code';
import type { FieldContext, FieldInputProps } from './types';

/** El autocompletado de un editor de código de step: globales del worker, librerías y `host.*` en JavaScript; palabras clave, `call` y Roslyn en C#. */
export function useStepCodeCompletions(language: ReturnType<typeof toCodeLanguage>, context: FieldContext): CodeCompletionSource[] {
  const { scriptLibraries, scriptHostFunctions, code } = context;
  return useMemo((): CodeCompletionSource[] => {
    if (language === 'javascript') return [scriptCompletionSource({ libraries: scriptLibraries, hostFunctions: scriptHostFunctions })];
    if (language === 'csharp' && code?.csharp) return [code.csharp];
    return [];
  }, [language, scriptLibraries, scriptHostFunctions, code?.csharp]);
}

/**
 * Código de un step (`x-editor: code:<lenguaje>`, el `script` de un ScriptStep): editor con resaltado, autocompletado del lenguaje
 * (globales del worker en JavaScript; palabras clave, `call` y Roslyn en C#) y las marcas de los problemas del último «Validar».
 */
export function CodeField({ descriptor, value, onChange, control, context }: FieldInputProps) {
  const text = typeof value === 'string' ? value : '';
  const commit = (next: string) => onChange(next === '' && !descriptor.required ? undefined : next);
  const language = toCodeLanguage(descriptor.language);
  const { code } = context;
  const completions = useStepCodeCompletions(language, context);
  // En el diálogo de la rejilla no hay <label>: el nombre de la propiedad nombra el editor.
  return <CodeEditor aria-label={descriptor.name} {...control} language={language} value={text} onChange={commit} completions={completions} diagnostics={code?.diagnostics} />;
}
