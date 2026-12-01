import { useState } from 'react';
import { Button } from '../../shared/ui';
import { useEnvironment } from '../../state';
import { EntityList } from './forms/EntityList';
import { GlobalRoleSettings } from './GlobalRoleSettings';
import { addRole, removeRole, renameRole, updateRole } from './model/environmentOps';
import { RoleDefaultsForm, ROLE_DEFAULTS_ID, ROLE_DEFAULTS_LABEL } from './RoleDefaultsForm';
import { RoleForm } from './RoleForm';
import { usePluginPrompts } from './usePluginPrompts';
import type { EnvTabProps } from './tabProps';

export function RolesEditor(props: EnvTabProps) {
  const { model, update, issues } = props;
  const { prompts } = useEnvironment();
  const plugins = usePluginPrompts();
  const [selected, setSelected] = useState<string | null>(null);
  const defaultsSelected = selected === ROLE_DEFAULTS_ID;
  const current = defaultsSelected ? undefined : (model.roles.find((r) => r.uid === selected) ?? model.roles[0]);

  const add = () => {
    const next = addRole(model);
    update(() => next.model);
    setSelected(next.uid);
  };

  return (
    <div className="env-split">
      <EntityList
        label="Roles"
        items={[
          {
            id: ROLE_DEFAULTS_ID,
            label: ROLE_DEFAULTS_LABEL,
            special: true,
            invalid: issues.some((i) => i.uid === null && i.field.startsWith('roleDefaults.') && i.severity === 'error'),
          },
          ...model.roles.map((r) => ({ id: r.uid, label: r.name, invalid: issues.some((i) => i.uid === r.uid && i.severity === 'error') })),
        ]}
        selectedId={defaultsSelected ? ROLE_DEFAULTS_ID : (current?.uid ?? null)}
        onSelect={setSelected}
        emptyText="No hay roles."
        footer={
          <Button onClick={add} disabled={model.providers.length === 0} title={model.providers.length === 0 ? 'Crea antes un proveedor' : undefined}>
            Añadir rol
          </Button>
        }
      />
      <div className="env-stack">
        <GlobalRoleSettings {...props} />
        {defaultsSelected ? (
          <RoleDefaultsForm model={model} issues={issues} onChange={(inference) => update((m) => ({ ...m, roleDefaults: { ...m.roleDefaults, inference } }))} />
        ) : current ? (
          <RoleForm
            key={current.uid}
            model={model}
            role={current}
            issues={issues}
            promptNames={prompts}
            pluginPrompts={plugins.groups}
            onChange={(patch) => update((m) => updateRole(m, current.uid, patch))}
            onRename={(name) => update((m) => renameRole(m, current.uid, name))}
            onDelete={() => {
              update((m) => removeRole(m, current.uid));
              setSelected(null);
            }}
          />
        ) : (
          <p className="muted">Añade un rol para empezar.</p>
        )}
      </div>
    </div>
  );
}
