import { useState, type ReactNode } from 'react';
import type { EnvironmentDto } from '../../api/types';
import { Panel, Tabs, tabPanelProps } from '../../shared/ui';
import { usePackages } from '../../state';
import { PromptsEditor } from './PromptsEditor';
import { ProvidersEditor } from './ProvidersEditor';
import { RolesEditor } from './RolesEditor';
import { SaveBar } from './SaveBar';
import { SchemasEditor } from './SchemasEditor';
import { StorageEditor } from './StorageEditor';
import { TimeoutsEditor } from './TimeoutsEditor';
import { ToolsEditor } from './ToolsEditor';
import { useEnvironmentEditor } from './useEnvironmentEditor';
import { ProviderListingsProvider } from './useProviderListings';

type TabId = 'providers' | 'roles' | 'schemas' | 'prompts' | 'storage' | 'timeouts' | 'tools';
const TABS = [
  { id: 'providers', label: 'Proveedores' },
  { id: 'roles', label: 'Roles' },
  { id: 'schemas', label: 'Schemas' },
  { id: 'prompts', label: 'Prompts' },
  { id: 'storage', label: 'Almacenamiento' },
  { id: 'timeouts', label: 'Tiempos' },
  { id: 'tools', label: 'Herramientas' },
] as const;
const ID_PREFIX = 'env';

/** Las pestañas de una configuración de la biblioteca: los schemas y prompts son del paquete, no de la configuración. */
const LIBRARY_TABS = TABS.filter((t) => t.id !== 'schemas' && t.id !== 'prompts');

export interface EnvironmentEditorProps {
  environment: EnvironmentDto;
  /** Botones junto a «Guardar». */
  extraActions?: ReactNode;
  /** Edita una configuración de la biblioteca en lugar de la del paquete abierto. */
  library?: { name: string };
}

/** Pestañas y barra de guardado sobre el borrador. Se monta cuando la configuración ya está cargada. */
export function EnvironmentEditor({ environment, extraActions, library }: EnvironmentEditorProps) {
  const [tab, setTab] = useState<TabId>('providers');
  const editor = useEnvironmentEditor(environment, { standalone: library !== undefined });
  const { current } = usePackages();
  const tabProps = { model: editor.env.draft, update: editor.env.update, issues: editor.issues, dirty: editor.env.dirty };

  return (
    <Panel
      title={library ? `Configuración «${library.name}» (biblioteca)` : `Configuración de «${current?.name ?? ''}»`}
      className="env-panel"
      actions={
        <>
          {!library && extraActions}
          <SaveBar status={editor.status} error={editor.saveError} onSave={editor.requestSave} onDiscard={editor.discard} />
        </>
      }
    >
      <p className="muted env-hint">
        {library
          ? 'Los cambios se guardan en la biblioteca del workspace. No afectan a ningún paquete: la configuración se copia al aplicarla.'
          : 'Al guardar aquí, la configuración, los schemas y los prompts se escriben también en el .zip del paquete. Ctrl+S fuerza un guardado completo.'}
        {!library && (
          <>
            {' '}
            Los plugins no son del paquete sino de todo el workspace: están en <a href="#/installed">Plugins instalados</a>.
          </>
        )}
      </p>
      <Tabs tabs={library ? LIBRARY_TABS : TABS} value={tab} onChange={setTab} label="Secciones de la configuración" idPrefix={ID_PREFIX} />
      <ProviderListingsProvider dirty={editor.env.dirty} update={editor.env.update}>
        <div className="env-body" {...tabPanelProps(ID_PREFIX, tab)}>
          {tab === 'providers' && <ProvidersEditor {...tabProps} />}
          {tab === 'roles' && <RolesEditor {...tabProps} />}
          {tab === 'schemas' && <SchemasEditor drafts={editor.schemas} />}
          {tab === 'prompts' && <PromptsEditor drafts={editor.prompts} model={editor.env.draft} />}
          {tab === 'storage' && <StorageEditor {...tabProps} />}
          {tab === 'timeouts' && <TimeoutsEditor {...tabProps} />}
          {tab === 'tools' && <ToolsEditor {...tabProps} />}
        </div>
      </ProviderListingsProvider>
    </Panel>
  );
}
