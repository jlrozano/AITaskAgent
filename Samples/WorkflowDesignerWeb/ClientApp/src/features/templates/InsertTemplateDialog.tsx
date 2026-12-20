// Formulario de inserción de una plantilla (RF-21, RF-22): parámetros con los campos del inspector (los pasa la app), prefijo de
// instancia opcional y destino. Los obligatorios sin valor bloquean «Insertar»; los avisos del servidor (perfil o tool inexistente…)
// se muestran después sin bloquear nada.
import { useEffect, useMemo, useState } from 'react';
import { parameterErrors } from '../../api/client';
import type { JsonValue, TemplateDetailDto } from '../../api/types';
import { clickDestination, describeSlot, insertionDestinations, missingRequiredParameters, prefixError, type InsertDestination } from '../../domain';
import { Button, Dialog, Field, RequirementsList, useToast } from '../../shared/ui';
import { errorMessage, useApi, useCatalog, usePackages, useTemplateInsert, useTemplateUi, useWorkflow, type InsertRequest } from '../../state';
import type { ParametersFormComponent } from './types';

export interface InsertTemplateDialogProps {
  request: InsertRequest;
  ParametersForm: ParametersFormComponent;
}

export function InsertTemplateDialog({ request, ParametersForm }: InsertTemplateDialogProps) {
  const api = useApi();
  const { show } = useToast();
  const { current } = usePackages();
  const { document, selection } = useWorkflow();
  const { containerSpecs } = useCatalog();
  const { closeInsert } = useTemplateUi();
  const insert = useTemplateInsert();
  const [detail, setDetail] = useState<TemplateDetailDto | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [values, setValues] = useState<Record<string, JsonValue>>({});
  const [prefix, setPrefix] = useState('');
  const [busy, setBusy] = useState(false);
  const [errors, setErrors] = useState<string[]>([]);

  const destinations = useMemo<InsertDestination[]>(() => {
    const list = insertionDestinations(document, selection, containerSpecs);
    return request.target ? [{ id: 'drop', label: `Donde lo soltaste: ${describeSlot(request.target.slot)}`, ...request.target }, ...list] : list;
  }, [document, selection, containerSpecs, request.target]);
  const [destinationId, setDestinationId] = useState(() => (request.target ? 'drop' : clickDestination(document, selection, containerSpecs).id));
  const destination = destinations.find((d) => d.id === destinationId) ?? destinations[0]!;

  useEffect(() => {
    let alive = true;
    api.getTemplate(request.template).then(
      (d) => alive && setDetail(d),
      (e: unknown) => alive && setLoadError(errorMessage(e)),
    );
    return () => {
      alive = false;
    };
  }, [api, request.template]);

  const parameters = detail ? (detail.parameters ?? detail.template.parameters ?? undefined) : undefined;
  const missing = missingRequiredParameters(parameters, values);
  const prefixProblem = prefixError(prefix);
  const readOnly = current?.readOnly === true;
  const blocked = !detail || !current || readOnly || missing.length > 0 || prefixProblem !== null;

  const submit = async () => {
    if (blocked) return;
    setBusy(true);
    setErrors([]);
    try {
      const result = await insert(request.template, {
        params: values,
        ...(prefix ? { prefix } : {}),
        destination: { slot: destination.slot, index: destination.index },
      });
      const resources = [...result.resources.schemas.map((s) => `schema ${s}`), ...result.resources.prompts.map((p) => `prompt ${p}`)];
      show(`«${request.template}» insertada (${result.stepIds.length} steps${resources.length > 0 ? `; copiado: ${resources.join(', ')}` : ''}).`, 'success');
      for (const warning of result.warnings) show(warning, 'warning');
      closeInsert();
    } catch (e) {
      const byParameter = parameterErrors(e);
      setErrors(byParameter.length > 0 ? byParameter.map((p) => (p.parameter ? `${p.parameter}: ${p.message}` : p.message)) : [errorMessage(e)]);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog
      open
      title={`Insertar «${request.template}»`}
      onClose={closeInsert}
      className="tpl-dialog"
      footer={
        <>
          <Button onClick={closeInsert}>Cancelar</Button>
          <Button variant="primary" onClick={() => void submit()} disabled={blocked} busy={busy}>
            Insertar
          </Button>
        </>
      }
    >
      {loadError && <p role="alert">{loadError}</p>}
      {!detail && !loadError && <p className="muted">Cargando…</p>}
      {detail && (
        <div className="tpl-form">
          {detail.template.description && <p>{detail.template.description}</p>}
          <RequirementsList requires={detail.requires} />
          {detail.warnings.map((w) => (
            <p key={w} className="tpl-warning" role="note">
              {w}
            </p>
          ))}
          <ParametersForm
            parameters={parameters}
            values={values}
            onChange={(name, value) =>
              setValues((current) => {
                const { [name]: _old, ...rest } = current;
                return value === undefined ? rest : { ...rest, [name]: value };
              })
            }
          />
          {missing.length > 0 && (
            <p className="tpl-missing" role="status">
              Faltan parámetros obligatorios: {missing.join(', ')}.
            </p>
          )}
          <Field label="Prefijo de instancia" hint="Opcional: todos los ids pasan a «prefijo_id» (y, si ya existen, a «_2», «_3»…)." error={prefixProblem}>
            {(control) => <input {...control} type="text" value={prefix} onChange={(e) => setPrefix(e.target.value)} />}
          </Field>
          <Field label="Destino" hint="Se copian los steps ahí; el paquete no queda vinculado a la plantilla.">
            {(control) => (
              <select {...control} value={destination.id} onChange={(e) => setDestinationId(e.target.value)}>
                {destinations.map((d) => (
                  <option key={d.id} value={d.id}>
                    {d.label}
                  </option>
                ))}
              </select>
            )}
          </Field>
          {readOnly && <p role="alert">El paquete está abierto en solo lectura: no se puede insertar.</p>}
          {errors.length > 0 && (
            <ul className="tpl-errors" aria-label="Errores de la inserción">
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
