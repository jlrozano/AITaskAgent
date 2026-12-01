// Detalle de una plantilla de la biblioteca (RF-20): descripción, parámetros, requisitos, lo que lleva y la vista previa en lienzo
// de solo lectura (el layout de la plantilla o el autolayout; no hay imagen guardada).
import { Suspense, type ComponentType } from 'react';
import type { JsonSchema, TemplateDetailDto, WorkflowDocumentDto, WorkflowLayoutDto } from '../../api/types';
import { RequirementsList } from '../../shared/ui';

/** Lienzo de solo lectura: lo pasa la app (es `ReadOnlyWorkflowCanvas` de la feature `canvas`). */
export type TemplatePreviewComponent = ComponentType<{ document: WorkflowDocumentDto; layout?: Pick<WorkflowLayoutDto, 'collapsed' | 'direction'> | null }>;

function typeText(schema: JsonSchema): string {
  const types = (Array.isArray(schema.type) ? schema.type : schema.type ? [schema.type] : []).filter((t) => t !== 'null');
  return [types.join(' | ') || 'cualquiera', schema['x-editor'] ? `(${String(schema['x-editor'])})` : ''].filter(Boolean).join(' ');
}

export function ParametersTable({ parameters }: { parameters: JsonSchema | null | undefined }) {
  const entries = Object.entries(parameters?.properties ?? {});
  if (entries.length === 0) return <p className="muted">Sin parámetros.</p>;
  const required = new Set(parameters?.required ?? []);
  return (
    <table className="lib-params" aria-label="Parámetros">
      <thead>
        <tr>
          <th scope="col">Nombre</th>
          <th scope="col">Tipo</th>
          <th scope="col">Por defecto</th>
          <th scope="col">Descripción</th>
        </tr>
      </thead>
      <tbody>
        {entries.map(([name, schema]) => (
          <tr key={name}>
            <th scope="row">
              <code>{name}</code>
              {required.has(name) && schema.default === undefined && <span title="Obligatorio"> *</span>}
            </th>
            <td>{typeText(schema)}</td>
            <td>{schema.default === undefined ? '' : <code>{JSON.stringify(schema.default)}</code>}</td>
            <td>{schema.description ?? ''}</td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

export function TemplateDetail({ detail, Preview }: { detail: TemplateDetailDto; Preview: TemplatePreviewComponent }) {
  const parameters = detail.parameters ?? detail.template.parameters;
  return (
    <div className="lib-template">
      {detail.template.description && <p>{detail.template.description}</p>}
      {detail.warnings.map((w) => (
        <p key={w} className="tpl-warning" role="note">
          {w}
        </p>
      ))}
      <h4>Parámetros</h4>
      <ParametersTable parameters={parameters} />
      <h4>Requisitos</h4>
      <RequirementsList requires={detail.requires} />
      {(detail.schemas.length > 0 || detail.prompts.length > 0) && (
        <p className="muted">
          Lleva consigo: {[...detail.schemas.map((s) => `schema ${s}`), ...detail.prompts.map((p) => `prompt ${p}`)].join(', ')}.
        </p>
      )}
      <h4>Vista previa</h4>
      <div className="lib-template__preview">
        <Suspense fallback={<p className="muted">Cargando vista previa…</p>}>
          <Preview document={{ name: detail.template.name, steps: detail.template.steps }} layout={detail.layout} />
        </Suspense>
      </div>
    </div>
  );
}
