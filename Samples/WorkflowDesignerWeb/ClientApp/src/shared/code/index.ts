// Editor de código (CodeMirror 6, cargado aparte) y sus fuentes de autocompletado, puras y probables sin navegador.
export { CodeEditor, type CodeEditorProps } from './CodeEditor';
export { findCodeEditor, revealLine } from './reveal';
export { CODE_LANGUAGES, offsetOf, toCodeLanguage, toRange } from './types';
export type { CodeCompletion, CodeCompletionContext, CodeCompletionResult, CodeCompletionSource, CodeDiagnostic, CodeLanguage, CodeRangeDiagnostic } from './types';
export { scriptCompletionSource, scriptGlobals, SCRIPT_GLOBALS, type ScriptCompletionOptions, type ScriptMember } from './completion/scriptGlobals';
export { csharpStaticSource, STEP_CALL_MEMBERS } from './completion/csharpStatic';
export { csharpCompletionSource, type RemoteComplete, type RemoteCompletionList } from './completion/csharpSource';
export { jsonCursor, jsonSchemaCompletionSource, jsonSchemaCompletions, lintJson, JSON_SCHEMA_META, parseJsonAst, schemaAt, type SchemaNode } from './completion/jsonSchema';
export { contextKeysIn, templateCompletionSource, templateExpressionAt, type TemplateVariables } from './completion/templates';
