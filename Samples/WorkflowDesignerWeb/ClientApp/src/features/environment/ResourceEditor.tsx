// Editor maestro/detalle de recursos de texto del workspace (schemas y prompts): lista, alta, borrado con aviso de
// usos y área de edición. Cada pestaña lo envuelve con sus particularidades (formato JSON, variables de plantilla).
import { useEffect, useState, type ReactNode } from 'react';
import { CodeEditor, type CodeCompletionSource, type CodeLanguage, type SchemaNode } from '../../shared/code';
import { Button, Dialog, Field } from '../../shared/ui';
import { EntityList } from './forms/EntityList';
import { NewNameForm } from './forms/NewNameForm';
import type { ResourceDrafts } from './useResourceDrafts';

export interface ResourceEditorProps {
  /** «schema» o «prompt» (singular, minúsculas). */
  kind: string;
  drafts: ResourceDrafts;
  /** Dónde se usa el recurso (frases cortas). Si hay usos, borrar pide confirmación. Sin él, se borra sin preguntar. */
  usageOf?: (name: string) => string[];
  /** Botones extra de la barra del editor (p. ej. «Formatear»). */
  toolbar?: (name: string, text: string, setText: (text: string) => void) => ReactNode;
  /** Información bajo el área de texto (variables detectadas…). */
  notes?: (text: string) => ReactNode;
  /** Mensaje de error del texto actual. */
  error?: (name: string) => string | null;
  monospace?: boolean;
  /** Lenguaje del editor: `json` (schemas) o `text` (prompts, con `{{ }}` resaltado). */
  language?: CodeLanguage;
  /** Autocompletado propio (variables de plantilla en los prompts). */
  completions?: readonly CodeCompletionSource[];
  /** Solo JSON: schema que guía la edición (el metaschema al escribir un schema). */
  jsonSchema?: SchemaNode | null;
}

export function ResourceEditor({ kind, drafts, usageOf, toolbar, notes, error, monospace = true, language = 'text', completions, jsonSchema }: ResourceEditorProps) {
  const [selected, setSelected] = useState<string | null>(null);
  const [confirming, setConfirming] = useState<{ name: string; uses: string[] } | null>(null);
  const current = selected !== null && drafts.names.includes(selected) ? selected : (drafts.names[0] ?? null);
  const draft = current ? drafts.draftOf(current) : undefined;
  const { open } = drafts;

  useEffect(() => {
    if (current) open(current);
  }, [current, open]);

  const requestDelete = (name: string) => {
    const uses = usageOf?.(name) ?? [];
    if (uses.length > 0) setConfirming({ name, uses });
    else drafts.remove(name);
  };

  return (
    <div className="env-split">
      <EntityList
        label={`${kind === 'schema' ? 'Schemas' : 'Prompts'}`}
        items={drafts.names.map((name) => ({ id: name, label: name, invalid: name in drafts.errors }))}
        selectedId={current}
        onSelect={setSelected}
        emptyText={`No hay ${kind}s.`}
        footer={
          <NewNameForm
            kind={kind}
            isTaken={drafts.isTaken}
            onCreate={(name) => {
              drafts.create(name);
              setSelected(name);
            }}
          />
        }
      />
      {current ? (
        <div className="env-form">
          <div className="env-form__head">
            <h3>{current}</h3>
            <div className="env-toolbar">
              {draft && toolbar?.(current, draft.text, (text) => drafts.setText(current, text))}
              <Button variant="danger" size="sm" onClick={() => requestDelete(current)}>
                Borrar {kind}
              </Button>
            </div>
          </div>
          {!draft ? (
            <p className="muted">Cargando…</p>
          ) : draft.loadError ? (
            <p role="alert" className="ui-field__error">
              No se pudo cargar: {draft.loadError}
            </p>
          ) : (
            <>
              <Field label={`Contenido del ${kind} ${current}`} error={error?.(current) ?? drafts.errors[current]}>
                {(c) => (
                  <CodeEditor
                    {...c}
                    className={monospace ? 'env-editor env-editor--mono' : 'env-editor'}
                    language={language}
                    rows={18}
                    value={draft.text}
                    completions={completions}
                    jsonSchema={jsonSchema}
                    onChange={(text) => drafts.setText(current, text)}
                  />
                )}
              </Field>
              {notes?.(draft.text)}
            </>
          )}
        </div>
      ) : (
        <p className="muted">Añade un {kind} para empezar.</p>
      )}
      <Dialog
        open={confirming !== null}
        title={`Borrar el ${kind} en uso`}
        onClose={() => setConfirming(null)}
        footer={
          <>
            <Button onClick={() => setConfirming(null)}>Cancelar</Button>
            <Button
              variant="danger"
              onClick={() => {
                if (confirming) drafts.remove(confirming.name);
                setConfirming(null);
              }}
            >
              Borrar de todos modos
            </Button>
          </>
        }
      >
        {confirming && (
          <>
            <p>
              El {kind} «{confirming.name}» está en uso; si lo borras esas referencias quedarán rotas:
            </p>
            <ul>
              {confirming.uses.map((use) => (
                <li key={use}>{use}</li>
              ))}
            </ul>
          </>
        )}
      </Dialog>
    </div>
  );
}
