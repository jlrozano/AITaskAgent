// Lo que una plantilla necesita de un paquete (§7.5), en una lista de definiciones. La usan la lista de la biblioteca y el
// diálogo de inserción; no pinta nada si la plantilla no pide nada.
import type { TemplateRequirementsDto } from '../../api/types';

const ROWS: { key: keyof TemplateRequirementsDto; label: string }[] = [
  { key: 'profiles', label: 'Perfiles' },
  { key: 'profileParameters', label: 'Perfil a elegir en' },
  { key: 'schemas', label: 'Schemas' },
  { key: 'prompts', label: 'Prompts' },
  { key: 'tools', label: 'Tools' },
];

export function RequirementsList({ requires }: { requires: TemplateRequirementsDto | undefined }) {
  const rows = ROWS.filter((row) => (requires?.[row.key]?.length ?? 0) > 0);
  if (!requires || rows.length === 0) return <p className="muted">No necesita perfiles, schemas, prompts ni tools del paquete.</p>;
  return (
    <dl className="ui-requirements" aria-label="Requisitos">
      {rows.map((row) => (
        <div key={row.key}>
          <dt>{row.label}</dt>
          <dd>{requires[row.key].join(', ')}</dd>
        </div>
      ))}
    </dl>
  );
}
