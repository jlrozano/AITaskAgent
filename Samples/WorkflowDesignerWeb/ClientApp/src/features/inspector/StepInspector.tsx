// Inspector de uno o varios steps. Pestañas «Propiedades» (cabecera, estructura, rejilla, contenedores) y «Hooks» (rejilla).
// Con varios steps (multiselección) se editan las propiedades y los slots que comparten, y cada edición es un solo paso de historial.
import { useMemo, useState } from 'react';
import type { JsonValue, StepNodeDto, StepTypeDto } from '../../api/types';
import { IMPLICIT_GROUP_TAG, stepIdError } from '../../domain';
import { commonFields, commonSlots } from '../../domain/commonFields';
import type { StepPatch } from '../../domain';
import { useCatalog, useCSharpCompletion, useEnvironment, useHooks, useScripts, useTemplateCompletion, useTools, useValidation, useWorkflow } from '../../state';
import { Button } from '../../shared/ui';
import { Tabs, tabPanelProps } from '../../shared/ui/Tabs';
import { CodeLanguageSwitch } from './CodeLanguageSwitch';
import { CSharpDiagnostics, codeErrorsOf } from './CSharpDiagnostics';
import { ContainersSection } from './ContainersSection';
import { HooksGrid, PropertyGrid, type HooksGridChange, type PropertyChange } from './grid';
import { loadSplit, saveSplit } from './grid/splitState';
import { HookCodeDialog } from './HookCodeDialog';
import { HooksNotes } from './HooksNotes';
import { MultiHeader } from './MultiHeader';
import { schemaToFields, unknownFields, type FieldDescriptor } from './schemaToFields';
import { useToolsTrust } from './toolsTrust';
import { StepCodeGridDialog, STEP_CODE_PROPERTY, type StepCodeType } from './StepCodeDialog';
import { StepCodeSection } from './StepCodeSection';
import { StepHeader } from './StepHeader';
import { TemplateOriginNote } from './TemplateOriginNote';
import { LegacyDependsOnNote, SchemaSelect } from './StructuralFields';

type InspectorTab = 'properties' | 'hooks';
const TABS = [
  { id: 'properties', label: 'Propiedades' },
  { id: 'hooks', label: 'Hooks' },
] as const;
const ID_PREFIX = 'inspector';

/** Campos de un step: los del esquema de su tipo más las propiedades que el esquema no declara (se conservan). */
function fieldsOf(step: StepNodeDto, type: StepTypeDto | undefined): FieldDescriptor[] {
  const known = schemaToFields(type?.parameters, step.type);
  return [...known, ...unknownFields(step.properties, new Set(known.map((f) => f.name)))];
}

export function StepInspector({ steps }: { steps: StepNodeDto[] }) {
  const { document, errors, inspectorActions: actions } = useWorkflow();
  const { byTag } = useCatalog();
  const { profiles, prompts, schemas: packageSchemas } = useEnvironment();
  const { hooks: registered, responseTypes, scriptFunctions } = useHooks();
  const { tools } = useTools();
  const toolsTrust = useToolsTrust();
  const { libraries, hostFunctions } = useScripts();
  const { remote, busy: validating, validate } = useValidation();
  const [tab, setTab] = useState<InspectorTab>('properties');

  // Los schemas del paquete y las clases [ResponseType] de su unidad C#: un step puede nombrar cualquiera de los dos.
  const schemas = [...packageSchemas, ...responseTypes.filter((n) => !packageSchemas.includes(n))];
  const single = steps.length === 1 ? steps[0]! : null;
  // Editor de código del step: errores del último «Validar» con su línea dentro del código, C# con Roslyn y plantillas {{ }}.
  const codeErrors = single ? codeErrorsOf(remote ?? [], single.id) : [];
  const csharp = useCSharpCompletion(single?.id ?? null);
  const templates = useTemplateCompletion();
  const codeDiagnostics = useMemo(
    () => codeErrors.map((e) => ({ line: e.codeLine!, column: e.column, severity: 'error' as const, message: e.message.replace(/^Step '[^']*': /, '') })),
    // `remote` cambia con cada validación; los errores del step se derivan de él.
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [remote, single?.id],
  );
  // Un step de código (ScriptStep / CSharpStep) seleccionado solo: su código se edita en el diálogo de los hooks.
  const codeStep: { id: string; type: StepCodeType } | null = single && (single.type === 'ScriptStep' || single.type === 'CSharpStep') ? { id: single.id, type: single.type } : null;
  const codeStepId = codeStep?.id;
  const codeStepType = codeStep?.type;
  const context = useMemo(
    () => ({
      profiles,
      prompts,
      tools,
      ...(toolsTrust ? { toolsTrust } : {}),
      scriptLibraries: libraries.map((l) => l.name),
      scriptHostFunctions: hostFunctions,
      code: { diagnostics: codeDiagnostics, csharp, templates, ...(codeStepId && codeStepType ? { step: { id: codeStepId, type: codeStepType } } : {}) },
    }),
    [profiles, prompts, tools, toolsTrust, libraries, hostFunctions, codeDiagnostics, csharp, templates, codeStepId, codeStepType],
  );

  const types = steps.map((s) => byTag[s.type ?? IMPLICIT_GROUP_TAG]);
  const fields = useMemo(
    () => commonFields(steps.map((s) => fieldsOf(s, byTag[s.type ?? IMPLICIT_GROUP_TAG]))),
    [steps, byTag],
  );
  const values = steps.map((s) => s.properties);
  const split = useMemo(loadSplit, []);
  const gridKey = steps.map((s) => s.id).join('|');

  const slots = commonSlots(types.map((t) => (t?.structural.includes('hooks') ? (t.hookSlots ?? []) : [])));
  const showValidators = types.every((t) => t?.structural.includes('validators'));
  const showResultValidators = types.every((t) => t?.structural.includes('resultValidators'));

  // Una edición de varios steps es UN paso de historial (updateSteps); con uno, el updateStep de siempre.
  const write = (patches: { id: string; patch: StepPatch }[]) =>
    patches.length === 1 ? actions.updateStep(patches[0]!.id, patches[0]!.patch) : actions.updateSteps(patches);
  const setProperty = (name: string, changes: PropertyChange[]) =>
    write(changes.map((c) => ({ id: steps[c.index]!.id, patch: { properties: { [name]: c.value as JsonValue | undefined } } })));
  const setHooks = (changes: HooksGridChange[]) => write(changes.map((c) => ({ id: steps[c.index]!.id, patch: c.patch })));

  const ids = new Set(steps.map((s) => s.id));
  const stepErrors = errors.filter((e) => e.stepId !== undefined && ids.has(e.stepId));
  const missingTypes = steps.filter((s) => s.type !== undefined && !byTag[s.type]);

  // Los errores del compilador (o de sintaxis de un script) con línea dentro del código se muestran bajo las propiedades, con la línea citada.
  const isScript = single?.type === 'ScriptStep';
  const codeProperty = isScript ? 'script' : 'code';
  const code = single && typeof single.properties[codeProperty] === 'string' ? (single.properties[codeProperty] as string) : '';
  const type = types[0];

  return (
    <div className="inspector">
      {single ? (
        <>
          <StepHeader
            id={single.id}
            tag={single.type ?? IMPLICIT_GROUP_TAG}
            implicit={single.type === undefined}
            description={type?.description}
            plugin={type?.plugin}
            validateId={(candidate) => stepIdError(document, single.id, candidate)}
            onRename={(id) => actions.updateStep(single.id, { id })}
            onRemove={() => actions.removeStep(single.id)}
          />
          <TemplateOriginNote stepId={single.id} />
        </>
      ) : (
        <MultiHeader steps={steps} />
      )}
      {stepErrors.length > 0 && (
        <ul className="inspector-errors" aria-label="Errores de validación">
          {stepErrors.map((e) => (
            <li key={`${e.stepId}:${e.message}`} role="alert">
              {single ? e.message : `${e.stepId}: ${e.message}`}
            </li>
          ))}
        </ul>
      )}
      {missingTypes.map((s) => (
        <p key={s.id} className="inspector-warning" role="note">
          El tipo «{s.type}» no está en el catálogo: sus propiedades se conservan pero no hay formulario. Si lo aporta un plugin, instálalo en <a href="#/installed">Plugins instalados</a> (cabecera; de NuGet, un .nupkg o una carpeta de plugins): no se puede validar ni ejecutar sin él.
        </p>
      ))}

      <Tabs tabs={TABS} value={tab} onChange={setTab} label="Secciones del Inspector" idPrefix={ID_PREFIX} />
      <div {...tabPanelProps(ID_PREFIX, tab)} className="inspector-tabpanel">
        {tab === 'properties' ? (
          <>
            {single && <CodeLanguageSwitch step={single} byTag={byTag} onChange={(patch) => actions.updateStep(single.id, patch)} />}
            {single && (
              <section aria-label="Estructura">
                {single.dependsOn !== undefined && <LegacyDependsOnNote dependsOn={single.dependsOn} />}
                {type?.structural.includes('inputSchema') && (
                  <SchemaSelect name="inputSchema" value={single.inputSchema} schemas={schemas} onChange={(v) => actions.updateStep(single.id, { inputSchema: v })} />
                )}
                {type?.structural.includes('outputSchema') && (
                  <SchemaSelect name="outputSchema" value={single.outputSchema} schemas={schemas} onChange={(v) => actions.updateStep(single.id, { outputSchema: v })} />
                )}
              </section>
            )}
            {single && codeStep && (
              <StepCodeSection
                stepId={single.id}
                stepType={codeStep.type}
                code={code}
                required={fields.some((f) => f.name === STEP_CODE_PROPERTY[codeStep.type] && f.required)}
                context={context}
                onChange={(value) => setProperty(STEP_CODE_PROPERTY[codeStep.type], [{ index: 0, value }])}
              />
            )}
            <section aria-label="Propiedades del step">
              <PropertyGrid
                key={gridKey}
                dialogs={{ code: StepCodeGridDialog }}
                label={single ? 'Propiedades' : 'Propiedades comunes'}
                fields={fields}
                values={values}
                onChange={setProperty}
                context={context}
                defaultSplit={split}
                onSplitChange={saveSplit}
                emptyMessage={single ? 'Este step no tiene propiedades.' : 'Estos steps no comparten propiedades.'}
              />
              {single && type?.category === 'csharp' && (
                <p>
                  <Button size="sm" onClick={() => void validate()} busy={validating} title="Compila el código del paquete en el servidor y sitúa los errores en su línea.">
                    Compilar
                  </Button>
                  {remote !== null && codeErrors.length === 0 && <span className="muted"> Sin errores de compilación.</span>}
                </p>
              )}
              <CSharpDiagnostics errors={codeErrors} code={code} language={isScript ? 'javascript' : 'csharp'} field={codeProperty} />
            </section>
            {single && <ContainersSection step={single} specs={type?.containers ?? []} />}
          </>
        ) : (
          <>
            <HooksNotes steps={steps} />
            <HooksGrid
              key={gridKey}
              label={single ? 'Hooks' : 'Hooks comunes'}
              slots={slots}
              registered={registered}
              schemas={schemas}
              scriptFunctions={scriptFunctions}
              values={steps.map((s) => ({ hooks: s.hooks, validators: s.validators, resultValidators: s.resultValidators }))}
              onChange={setHooks}
              showValidators={showValidators}
              showResultValidators={showResultValidators}
              codeDialog={HookCodeDialog}
              baseName={single ? single.id : 'Steps'}
              {...(single && (single.outputSchema || single.inputSchema)
                ? { stepSchemas: { ...(single.outputSchema ? { output: single.outputSchema } : {}), ...(single.inputSchema ? { input: single.inputSchema } : {}) } }
                : {})}
              defaultSplit={split}
              onSplitChange={saveSplit}
            />
          </>
        )}
      </div>
    </div>
  );
}
