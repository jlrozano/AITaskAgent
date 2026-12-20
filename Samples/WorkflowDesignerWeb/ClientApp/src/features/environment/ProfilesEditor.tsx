import { useState } from 'react';
import { Button } from '../../shared/ui';
import { EntityList } from './forms/EntityList';
import { GlobalProfileSettings } from './GlobalProfileSettings';
import { addProfile, removeProfile, renameProfile, updateProfile } from './model/environmentOps';
import { ProfileDefaultsForm, PROFILE_DEFAULTS_ID, PROFILE_DEFAULTS_LABEL } from './ProfileDefaultsForm';
import { ProfileForm } from './ProfileForm';
import type { EnvTabProps } from './tabProps';

export function ProfilesEditor(props: EnvTabProps) {
  const { model, update, issues } = props;
  const [selected, setSelected] = useState<string | null>(null);
  const defaultsSelected = selected === PROFILE_DEFAULTS_ID;
  const current = defaultsSelected ? undefined : (model.profiles.find((r) => r.uid === selected) ?? model.profiles[0]);

  const add = () => {
    const next = addProfile(model);
    update(() => next.model);
    setSelected(next.uid);
  };

  return (
    <div className="env-split">
      <EntityList
        label="Perfiles"
        items={[
          {
            id: PROFILE_DEFAULTS_ID,
            label: PROFILE_DEFAULTS_LABEL,
            special: true,
            invalid: issues.some((i) => i.uid === null && i.field.startsWith('profileDefaults.') && i.severity === 'error'),
          },
          ...model.profiles.map((r) => ({ id: r.uid, label: r.name, invalid: issues.some((i) => i.uid === r.uid && i.severity === 'error') })),
        ]}
        selectedId={defaultsSelected ? PROFILE_DEFAULTS_ID : (current?.uid ?? null)}
        onSelect={setSelected}
        emptyText="No hay perfiles."
        footer={
          <Button onClick={add} disabled={model.providers.length === 0} title={model.providers.length === 0 ? 'Crea antes un proveedor' : undefined}>
            Añadir perfil
          </Button>
        }
      />
      <div className="env-stack">
        <GlobalProfileSettings {...props} />
        {defaultsSelected ? (
          <ProfileDefaultsForm model={model} issues={issues} onChange={(inference) => update((m) => ({ ...m, profileDefaults: { ...m.profileDefaults, inference } }))} />
        ) : current ? (
          <ProfileForm
            key={current.uid}
            model={model}
            profile={current}
            issues={issues}
            onChange={(patch) => update((m) => updateProfile(m, current.uid, patch))}
            onRename={(name) => update((m) => renameProfile(m, current.uid, name))}
            onDelete={() => {
              update((m) => removeProfile(m, current.uid));
              setSelected(null);
            }}
          />
        ) : (
          <p className="muted">Añade un perfil para empezar.</p>
        )}
      </div>
    </div>
  );
}
