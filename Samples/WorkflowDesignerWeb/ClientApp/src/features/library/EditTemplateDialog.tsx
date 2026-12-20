// Editar una plantilla de la biblioteca (RF-24, RF-25 acotado): descripción y parámetros. El contenido (los steps y su layout) se
// conserva tal cual: abrirlo como un paquete en el lienzo no es viable sin una sesión de edición de plantilla (el Core no la tiene)
// y el inspector no admite `${{ params.x }}` en campos numéricos. El `PUT` no envía schemas ni prompts: el servidor conserva los que
// la plantilla ya lleva (la API solo devuelve sus nombres), así que guardar no los pierde.
import { useState } from 'react';
import { templateErrors } from '../../api/client';
import type { TemplateDetailDto } from '../../api/types';
import { Button, Dialog, Field } from '../../shared/ui';
import { errorMessage, useApi } from '../../state';
import { draftErrors, fromDrafts, toDrafts, type ParamDraft, type ParamType } from './templateEdit';

export interface EditTemplateDialogProps {
  name: string;
  detail: TemplateDetailDto;
  onClose: () => void;
  onSaved: () => void;
}

const TYPES: ParamType[] = ['string', 'integer', 'number', 'boolean'];

export function EditTemplateDialog({ name, detail, onClose, onSaved }: EditTemplateDialogProps) {
  const api = useApi();
  const original = detail.parameters ?? detail.template.parameters ?? null;
  const [description, setDescription] = useState(detail.template.description ?? '');
  const [drafts, setDrafts] = useState<ParamDraft[]>(() => toDrafts(original));
  const [busy, setBusy] = useState(false);
  const [errors, setErrors] = useState<string[]>([]);
  const problems = draftErrors(drafts);
  const blocked = Object.keys(problems).length > 0;
  const update = (index: number, patch: Partial<ParamDraft>) => setDrafts((all) => all.map((d, i) => (i === index ? { ...d, ...patch } : d)));

  const save = async () => {
    setBusy(true);
    setErrors([]);
    try {
      await api.saveTemplate(name, {
        ...(description.trim() ? { description: description.trim() } : {}),
        parameters: fromDrafts(drafts, original) ?? null,
        steps: detail.template.steps,
        layout: detail.layout ?? null,
      });
      onSaved();
    } catch (e) {
      const list = templateErrors(e);
      setErrors(list.length > 0 ? list : [errorMessage(e)]);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog
      open
      title={`Editar «${name}»`}
      onClose={onClose}
      className="tpl-dialog"
      footer={
        <>
          <Button onClick={onClose}>Cancelar</Button>
          <Button variant="primary" onClick={() => void save()} disabled={blocked} busy={busy}>
            Guardar cambios
          </Button>
        </>
      }
    >
      <div className="tpl-form">
        <p className="muted">Se editan la descripción y los parámetros. Los steps no se tocan: para cambiarlos, guarda de nuevo la selección desde un paquete («Reemplazar»).</p>
        <Field label="Descripción">{(control) => <textarea {...control} rows={2} value={description} onChange={(e) => setDescription(e.target.value)} />}</Field>
        <fieldset className="tpl-candidates">
          <legend>Parámetros</legend>
          {drafts.length === 0 && <p className="muted">Sin parámetros.</p>}
          {drafts.map((d, i) => (
            <div key={d.added ? `new-${i}` : d.name} className="tpl-candidate" role="group" aria-label={`Parámetro ${d.name}`}>
              <div className="tpl-candidate__fields">
                <Field label={`Nombre (${d.name || 'nuevo'})`} error={problems[d.name] ?? null}>
                  {(control) => <input {...control} type="text" readOnly={!d.added} value={d.name} onChange={(e) => update(i, { name: e.target.value })} />}
                </Field>
                {d.type === null ? (
                  <p className="muted">Tipo que aquí no se edita; se conserva.</p>
                ) : (
                  <Field label={`Tipo (${d.name})`}>
                    {(control) => (
                      <select {...control} value={d.type ?? 'string'} disabled={!d.added} onChange={(e) => update(i, { type: e.target.value as ParamType })}>
                        {TYPES.map((t) => (
                          <option key={t}>{t}</option>
                        ))}
                      </select>
                    )}
                  </Field>
                )}
                <Field label={`Descripción (${d.name})`}>{(control) => <input {...control} type="text" value={d.description} onChange={(e) => update(i, { description: e.target.value })} />}</Field>
                {d.type !== null && (
                  <Field label={`Valor por defecto (${d.name})`}>{(control) => <input {...control} type="text" value={d.defaultText} onChange={(e) => update(i, { defaultText: e.target.value })} />}</Field>
                )}
                {d.type === 'string' && (
                  <Field label={`Selector (${d.name})`}>
                    {(control) => (
                      <select {...control} value={d.editor} onChange={(e) => update(i, { editor: e.target.value as ParamDraft['editor'] })}>
                        <option value="">texto</option>
                        <option value="profile">perfil del paquete</option>
                        <option value="prompt">prompt del paquete</option>
                      </select>
                    )}
                  </Field>
                )}
              </div>
              <div className="tpl-candidate__pick">
                <label className="tpl-overwrite">
                  <input type="checkbox" checked={d.required} onChange={(e) => update(i, { required: e.target.checked })} />
                  <span>Obligatorio ({d.name})</span>
                </label>
                <Button size="sm" variant="danger" onClick={() => setDrafts((all) => all.filter((_, j) => j !== i))}>
                  Quitar {d.name}
                </Button>
              </div>
            </div>
          ))}
          <Button size="sm" onClick={() => setDrafts((all) => [...all, { name: '', type: 'string', description: '', defaultText: '', required: false, editor: '', added: true }])}>
            Añadir parámetro
          </Button>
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
    </Dialog>
  );
}
