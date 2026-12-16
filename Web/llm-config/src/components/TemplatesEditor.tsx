import { useCallback, useEffect, useState } from "react";
import { errorText, type TemplatesClient } from "../client.ts";
import { useLabels } from "../context.tsx";
import { fmt } from "../labels.ts";
import { isValidTemplateName, type TemplateInfo } from "../protocol.ts";
import { Button, EntityList, Field } from "./ui.tsx";

export interface TemplatesEditorProps {
  client: TemplatesClient;
  /** Avisa de que la lista de nombres cambió (alta, baja). */
  onChanged?: () => void;
}

/** Plantillas de texto (SystemPrompt): lista, alta por nombre y un textarea monoespaciado. */
export function TemplatesEditor({ client, onChanged }: TemplatesEditorProps) {
  const labels = useLabels();
  const [items, setItems] = useState<TemplateInfo[] | null>(null);
  const [selected, setSelected] = useState<string | null>(null);
  const [text, setText] = useState("");
  const [saved, setSaved] = useState<string | null>(null);
  const [newName, setNewName] = useState("");
  const [nameError, setNameError] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [note, setNote] = useState<string | null>(null);
  const [confirming, setConfirming] = useState(false);

  const reload = useCallback(async () => {
    try {
      setItems(await client.list());
    } catch (e) {
      setError(errorText(e));
      setItems([]);
    }
  }, [client]);
  useEffect(() => void reload(), [reload]);

  const open = async (name: string) => {
    setSelected(name);
    setConfirming(false);
    setNote(null);
    setError(null);
    try {
      const t = await client.get(name);
      setText(t.text);
      setSaved(t.text);
    } catch (e) {
      setError(errorText(e));
    }
  };

  const create = () => {
    const name = newName.trim();
    if (!isValidTemplateName(name)) return setNameError(labels.templateNameInvalid);
    if (items?.some((t) => t.name.toLowerCase() === name.toLowerCase())) return setNameError(fmt(labels.templateTaken, name));
    setNameError(null);
    setNewName("");
    setItems((c) => [...(c ?? []), { name, size: 0 }].sort((a, b) => a.name.localeCompare(b.name)));
    setSelected(name);
    setText("");
    // `null`: aún no existe en el servidor (cualquier texto, incluso vacío, se puede guardar).
    setSaved(null);
    setNote(null);
  };

  const save = async () => {
    if (!selected) return;
    try {
      const info = await client.save(selected, text);
      setSaved(text);
      setNote(labels.templateSaved);
      setError(null);
      setItems((c) => (c ?? []).map((t) => (t.name === selected ? info : t)));
      onChanged?.();
    } catch (e) {
      setError(errorText(e));
    }
  };

  const remove = async () => {
    if (!selected) return;
    try {
      if (saved !== null) await client.remove(selected);
    } catch (e) {
      return setError(errorText(e));
    }
    setSelected(null);
    setConfirming(false);
    await reload();
    onChanged?.();
  };

  const dirty = selected !== null && text !== saved;
  return (
    <div className="alc-split">
      <EntityList
        label={labels.templates}
        items={(items ?? []).map((t) => ({ id: t.name, label: t.name }))}
        selectedId={selected}
        onSelect={(id) => void open(id)}
        emptyText={items === null ? labels.templatesLoading : labels.noTemplates}
        unnamed={labels.unnamed}
        invalidText=""
        footer={
          <form
            className="alc-newname"
            onSubmit={(e) => {
              e.preventDefault();
              create();
            }}
          >
            <Field label={labels.newTemplate} error={nameError}>
              {(c) => <input {...c} value={newName} onChange={(e) => setNewName(e.target.value)} />}
            </Field>
            <Button type="submit" size="sm">
              {labels.addTemplate}
            </Button>
          </form>
        }
      />
      <div className="alc-form">
        {selected && (
          <>
            <div className="alc-form__head">
              <h3>{selected}</h3>
              {confirming ? (
                <span className="alc-row">
                  <Button variant="danger" size="sm" onClick={() => void remove()}>
                    {labels.confirmDelete}
                  </Button>
                  <Button size="sm" onClick={() => setConfirming(false)}>
                    {labels.cancel}
                  </Button>
                </span>
              ) : (
                <Button variant="danger" size="sm" onClick={() => setConfirming(true)}>
                  {labels.templateDelete}
                </Button>
              )}
            </div>
            <Field label={fmt(labels.templateText, selected)} hint={labels.templateHint}>
              {(c) => <textarea {...c} className="alc-mono alc-template" rows={16} spellCheck={false} value={text} onChange={(e) => setText(e.target.value)} />}
            </Field>
            <div className="alc-row">
              <Button variant="primary" onClick={() => void save()} disabled={!dirty}>
                {labels.templateSave}
              </Button>
              <span className="alc-muted">{dirty ? labels.templateDirty : fmt(labels.templateSize, text.length)}</span>
              {note && !dirty && (
                <span className="alc-note" role="status">
                  {note}
                </span>
              )}
            </div>
          </>
        )}
        {error && (
          <p className="alc-error" role="alert">
            {error}
          </p>
        )}
      </div>
    </div>
  );
}
