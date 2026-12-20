// «Guardar como plantilla…» (RF-23, §7.6): un step con su subárbol o un rango de hermanos consecutivos. El servidor propone los
// valores que pueden ser parámetros (marcados solo los perfiles); lo marcado se sustituye por `${{ params.x }}` con su valor actual
// como `default`. Schemas y prompts que los steps nombran viajan con la plantilla.
import { useEffect, useState } from 'react';
import { ApiError, templateErrors } from '../../api/client';
import type { TemplateSelectionDto } from '../../api/types';
import { validateName } from '../../domain';
import { Button, Dialog, Field, useToast } from '../../shared/ui';
import { errorMessage, useApi, useLibraryTemplates, usePackages, useTemplateUi, useWorkflow } from '../../state';
import { KIND_LABEL, chosenParameters, initialRows, rowErrors, type CandidateRows } from './saveModel';

export function SaveAsTemplateDialog({ stepIds }: { stepIds: string[] }) {
  const api = useApi();
  const { show } = useToast();
  const { current } = usePackages();
  const { document } = useWorkflow();
  const { closeSave, notifyTemplatesChanged } = useTemplateUi();
  const { items } = useLibraryTemplates();
  const [info, setInfo] = useState<TemplateSelectionDto | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [rows, setRows] = useState<CandidateRows>({});
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [overwrite, setOverwrite] = useState(false);
  /** El servidor dijo que el nombre existe (la lista de la paleta puede ir por detrás). */
  const [conflict, setConflict] = useState(false);
  const [busy, setBusy] = useState(false);
  const [errors, setErrors] = useState<string[]>([]);

  useEffect(() => {
    if (!current) return undefined;
    let alive = true;
    api.suggestTemplate({ package: current.id, stepIds, document }).then(
      (selection) => {
        if (!alive) return;
        setInfo(selection);
        setRows(initialRows(selection.candidates));
      },
      (e: unknown) => alive && setLoadError(errorMessage(e)),
    );
    return () => {
      alive = false;
    };
    // Se pide una vez al abrir (el documento va tal como estaba entonces): no se repite si cambia después.
  }, [api, current?.id, stepIds]);

  const exists = conflict || items.some((i) => i.name.toLowerCase() === name.toLowerCase());
  const nameError = validateName(name, overwrite ? [] : items.map((i) => i.name), 'una plantilla llamada');
  const problems = rowErrors(rows);
  const blocked = !info || !current || nameError !== null || Object.keys(problems).length > 0;
  const update = (key: string, patch: Partial<CandidateRows[string]>) => setRows((all) => ({ ...all, [key]: { ...all[key]!, ...patch } }));

  const save = async () => {
    if (blocked || !info || !current) return;
    setBusy(true);
    setErrors([]);
    try {
      const item = await api.createTemplate({
        name,
        ...(description.trim() ? { description: description.trim() } : {}),
        fromPackage: current.id,
        stepIds: info.stepIds,
        parameters: chosenParameters(info.candidates, rows),
        document,
        ...(overwrite ? { overwrite: true } : {}),
      });
      notifyTemplatesChanged();
      show(`Plantilla «${item.name}» guardada en la biblioteca.`, 'success');
      closeSave();
    } catch (e) {
      if (e instanceof ApiError && e.code === 'library_name_conflict') setConflict(true);
      const detail = templateErrors(e);
      setErrors(detail.length > 0 ? detail : [errorMessage(e)]);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog
      open
      title="Guardar como plantilla"
      onClose={closeSave}
      className="tpl-dialog"
      footer={
        <>
          <Button onClick={closeSave}>Cancelar</Button>
          <Button variant="primary" onClick={() => void save()} disabled={blocked} busy={busy}>
            Guardar plantilla
          </Button>
        </>
      }
    >
      {!current && <p role="alert">Abre un paquete para guardar una plantilla.</p>}
      {loadError && <p role="alert">{loadError}</p>}
      {current && !info && !loadError && <p className="muted">Cargando…</p>}
      {info && (
        <div className="tpl-form">
          <p>
            Se guardan {info.stepIds.length === 1 ? 'el step' : 'los steps'} <code>{info.stepIds.join(', ')}</code>
            {info.stepIds.length === 1 ? ' con su subárbol' : ' (hermanos consecutivos, con sus subárboles)'}.
            {(info.schemas.length > 0 || info.prompts.length > 0) && ` Llevan consigo ${[...info.schemas.map((s) => `el schema ${s}`), ...info.prompts.map((p) => `el prompt ${p}`)].join(', ')}.`}
          </p>
          {info.warnings.map((w) => (
            <p key={w} className="tpl-warning" role="note">
              {w}
            </p>
          ))}
          <Field label="Nombre de la plantilla" error={name !== '' ? nameError : null}>
            {(control) => <input {...control} autoFocus type="text" value={name} onChange={(e) => { setName(e.target.value); setConflict(false); }} />}
          </Field>
          {exists && (
            <label className="tpl-overwrite">
              <input type="checkbox" checked={overwrite} onChange={(e) => setOverwrite(e.target.checked)} />
              <span>Reemplazar la plantilla «{name}» que ya existe</span>
            </label>
          )}
          <Field label="Descripción">{(control) => <textarea {...control} rows={2} value={description} onChange={(e) => setDescription(e.target.value)} />}</Field>
          <fieldset className="tpl-candidates">
            <legend>Parámetros</legend>
            {info.candidates.length === 0 && <p className="muted">No hay valores que proponer como parámetro.</p>}
            {info.candidates.map((c) => (
              <div key={c.key} className="tpl-candidate">
                <label className="tpl-candidate__pick">
                  <input type="checkbox" checked={rows[c.key]?.selected ?? false} onChange={(e) => update(c.key, { selected: e.target.checked })} />
                  <span>
                    {KIND_LABEL[c.kind]}
                    {c.stepId ? ` de ${c.stepId}` : ''}: <code>{String(c.value)}</code>
                  </span>
                </label>
                {rows[c.key]?.selected && (
                  <div className="tpl-candidate__fields">
                    <Field label={`Nombre del parámetro (${c.key})`} error={problems[c.key] ?? null}>
                      {(control) => <input {...control} type="text" value={rows[c.key]!.name} onChange={(e) => update(c.key, { name: e.target.value })} />}
                    </Field>
                    <Field label={`Descripción del parámetro (${c.key})`}>
                      {(control) => <input {...control} type="text" value={rows[c.key]!.description} onChange={(e) => update(c.key, { description: e.target.value })} />}
                    </Field>
                  </div>
                )}
              </div>
            ))}
          </fieldset>
          {errors.length > 0 && (
            <ul className="tpl-errors" aria-label="Errores al guardar">
              {errors.map((e) => (
                <li key={e} role="alert">
                  {e}
                </li>
              ))}
            </ul>
          )}
        </div>
      )}
    </Dialog>
  );
}
