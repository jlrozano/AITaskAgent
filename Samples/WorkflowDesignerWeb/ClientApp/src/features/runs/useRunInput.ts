// Texto de la entrada de la ejecución: recordado por workflow, o el ejemplo del schema, o el genérico. Además
// valida contra el schema del primer step y ofrece sus ejemplos.
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { DEFAULT_INPUT, INPUT_EXAMPLES, loadLastInput, parseRunInput, saveLastInput, type InputExample } from './runInput';
import { describeSchemaKeys, exampleTextFromSchema, validateAgainstSchema } from './runInputFromSchema';
import { useInputSchema } from './useInputSchema';

export const SCHEMA_EXAMPLE_LABEL = 'Del schema';

export function useRunInput(fileName: string | null) {
  const info = useInputSchema();
  const schemaExample = useMemo(() => (info ? exampleTextFromSchema(info.schema) : null), [info]);
  const [input, setInput] = useState(() => loadLastInput(fileName) ?? DEFAULT_INPUT);
  const fileRef = useRef(fileName);
  fileRef.current = fileName;

  // Sin entrada recordada: el ejemplo del schema (cuando llega) o el genérico. Una recordada no se sobrescribe.
  useEffect(() => {
    setInput(loadLastInput(fileName) ?? schemaExample ?? DEFAULT_INPUT);
  }, [fileName, schemaExample]);

  const changeInput = useCallback((text: string) => {
    setInput(text);
    saveLastInput(fileRef.current, text);
  }, []);

  const parsed = useMemo(() => parseRunInput(input), [input]);
  const schemaIssues = useMemo(() => (parsed.ok && info ? validateAgainstSchema(parsed.value, info.schema) : []), [parsed, info]);
  const examples = useMemo<InputExample[]>(
    () => (schemaExample ? [{ label: SCHEMA_EXAMPLE_LABEL, text: schemaExample }, ...INPUT_EXAMPLES] : [...INPUT_EXAMPLES]),
    [schemaExample],
  );
  const expected = useMemo(
    () => (info ? { stepId: info.stepId, schemaName: info.name, keys: describeSchemaKeys(info.schema) } : null),
    [info],
  );
  const useSchemaExample = useCallback(() => {
    if (schemaExample) changeInput(schemaExample);
  }, [schemaExample, changeInput]);

  return { schema: info?.schema ?? null, input, changeInput, parsed, schemaIssues, examples, expected, useSchemaExample, hasSchemaExample: schemaExample !== null };
}
