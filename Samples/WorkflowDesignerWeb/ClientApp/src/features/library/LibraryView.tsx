// Vista Biblioteca `#/library/configs|templates/<nombre>` (§10): dos pestañas, Configuraciones y Plantillas. La pestaña y
// el elemento elegido viven en la URL; cambiar de pestaña o de elemento pasa por `navigate` (que consulta los cambios pendientes).
import type { HashRoute, LibraryTab, Navigate } from '../../shared/hooks/useHashRoute';
import { Tabs, tabPanelProps } from '../../shared/ui';
import { ConfigsTab } from './ConfigsTab';
import type { ConfigPanel } from './LibraryConfigEditor';
import type { TemplatePreviewComponent } from './TemplateDetail';
import { TemplatesTab } from './TemplatesTab';
import './library.css';

const TABS = [
  { id: 'configs', label: 'Configuraciones' },
  { id: 'templates', label: 'Plantillas' },
] as const;
const ID_PREFIX = 'lib';

export interface LibraryViewProps {
  route: HashRoute;
  navigate: Navigate;
  /** El editor de configuración de la app (`EnvironmentPanel`): la biblioteca edita sus configuraciones con el mismo. */
  ConfigPanel: ConfigPanel;
  /** Lienzo de solo lectura para la vista previa de una plantilla (`ReadOnlyWorkflowCanvas` de la app). */
  TemplatePreview: TemplatePreviewComponent;
}

export function LibraryView({ route, navigate, ConfigPanel, TemplatePreview }: LibraryViewProps) {
  const kind: LibraryTab = route.library?.kind ?? 'configs';
  const name = route.library?.name ?? null;
  const go = (next: LibraryTab, item: string | null, options?: { force?: boolean }) =>
    navigate({ view: 'library', package: null, library: { kind: next, name: item } }, options);

  return (
    <section className="lib" aria-label="Biblioteca">
      <header className="lib__head">
        <h2>Biblioteca</h2>
        <p className="muted">Elementos del workspace que se reutilizan siempre por copia: cambiarlos aquí no cambia ningún paquete.</p>
        <Tabs tabs={TABS} value={kind} onChange={(next) => go(next, null)} label="Contenido de la biblioteca" idPrefix={ID_PREFIX} />
      </header>
      <div className="lib__body" {...tabPanelProps(ID_PREFIX, kind)}>
        {kind === 'configs' ? (
          <ConfigsTab ConfigPanel={ConfigPanel} name={name} onSelect={(item, options) => go('configs', item, options)} />
        ) : (
          <TemplatesTab name={name} onSelect={(item, options) => go('templates', item, options)} Preview={TemplatePreview} />
        )}
      </div>
    </section>
  );
}
