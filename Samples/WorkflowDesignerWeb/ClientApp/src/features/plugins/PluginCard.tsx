import type { ReactNode } from 'react';
import type { ExtensionEntryDto, PluginDto, PluginExtensionDto, TrustRequestDto } from '../../api/types';
import { Button } from '../../shared/ui';
import { formatUpdatedAt } from '../../shared/format';
import { useCatalog } from '../../state';
import { SchemaTree } from '../environment/SchemaTree';
import { describeHookKind, describeProblemCode, isLive, ORIGIN_TEXT, SCOPE_TEXT, shortHash, STATE_TEXT, STATE_TONE } from './pluginModel';

export interface PluginCardProps {
  plugin: PluginDto;
  /** La petición de confianza de este plugin, si espera una. */
  pending: TrustRequestDto | undefined;
  busy: boolean;
  onReview: (pending: TrustRequestDto) => void;
  onRemove: (plugin: PluginDto) => void;
}

/** Un plugin: nombre, versión, origen, estado, carpeta, hash, ámbito y secciones plegables con lo que aporta. */
export function PluginCard({ plugin, pending, busy, onReview, onRemove }: PluginCardProps) {
  const tone = STATE_TONE[plugin.state];
  const live = isLive(plugin);
  const hasConfig = plugin.configurationSchema != null;
  const notes = plugin.notes;
  // Un servidor antiguo no los manda: ausente = ninguno.
  const scriptObjects = plugin.scriptObjects ?? [];
  const scriptLibraries = plugin.scriptLibraries ?? [];
  return (
    <li className={`pl-card pl-card--${tone}`} aria-label={`Plugin ${plugin.id}`} data-state={plugin.state} data-origin={plugin.origin}>
      <header className="pl-card__head">
        <h3 className="pl-card__title">
          {plugin.id} <span className="pl-card__version">{plugin.version}</span>
        </h3>
        <span className="pl-badges">
          <span className="pl-badge pl-badge--origin" title={plugin.origin === 'nuget' ? 'Paquete NuGet' : 'Carpeta usada en su sitio'}>
            {ORIGIN_TEXT[plugin.origin]}
          </span>
          <span className={`pl-badge pl-badge--${tone}`}>{STATE_TEXT[plugin.state]}</span>
        </span>
        <span className="pl-card__actions">
          {pending && (
            <Button size="sm" variant="primary" onClick={() => onReview(pending)}>
              Revisar
            </Button>
          )}
          {plugin.installedAtUtc && (
            <Button size="sm" variant="danger" busy={busy} onClick={() => onRemove(plugin)} aria-label={`Quitar ${plugin.id}`}>
              Quitar
            </Button>
          )}
        </span>
      </header>
      {plugin.description && <p className="pl-card__description">{plugin.description}</p>}

      <dl className="pl-facts">
        {plugin.folder && (
          <>
            <dt>Carpeta</dt>
            <dd>
              <code>{plugin.folder}</code>
            </dd>
          </>
        )}
        {plugin.scope && (
          <>
            <dt>Ámbito</dt>
            <dd>{SCOPE_TEXT[plugin.scope]}</dd>
          </>
        )}
        {plugin.sha512 && (
          <>
            <dt>SHA-512</dt>
            <dd>
              <code title={plugin.sha512}>{shortHash(plugin.sha512)}</code>
              <span className="muted"> {plugin.origin === 'folder' ? '(del árbol de la carpeta)' : '(del .nupkg)'}</span>
            </dd>
          </>
        )}
        {plugin.installedAtUtc && (
          <>
            <dt>Instalado</dt>
            <dd>{formatUpdatedAt(plugin.installedAtUtc)}</dd>
          </>
        )}
        {plugin.extension && (
          <>
            <dt>Punto de entrada</dt>
            <dd>
              <code>{plugin.extension.type}</code>
              <span className="muted">
                {' '}
                (<code>IExtension</code>
                {plugin.state === 'loaded' ? '' : ': su código solo se ejecuta tras aprobar'})
              </span>
            </dd>
          </>
        )}
      </dl>

      {plugin.error && plugin.state !== 'pending-trust' && (
        <p className="pl-card__error" role="alert" data-code={plugin.error.code}>
          <strong>{describeProblemCode(plugin.error.code)}</strong> <code>{plugin.error.code}</code>
          {plugin.error.message && <span> — {plugin.error.message}</span>}
        </p>
      )}
      {plugin.state === 'restart-required' && plugin.error?.code === 'removed' && (
        <p className="pl-warning" role="status">
          Se quitó del registro, pero sigue cargado en este proceso: desaparecerá al reiniciar el backend.
        </p>
      )}
      {plugin.state === 'restart-required' && plugin.error?.code !== 'removed' && (
        <p className="pl-warning" role="status">
          Reinicia el backend para cargar la {plugin.version}
          {plugin.loadedVersion ? ` (ahora está cargada la ${plugin.loadedVersion})` : ''}.
        </p>
      )}
      {plugin.state === 'pending-trust' && (
        <p className="muted">
          {pending
            ? 'Todavía no se ha cargado nada: «Revisar» enseña lo que cargaría y pide tu confianza.'
            : 'Espera tu confianza, pero la petición ya no está a la vista: «Buscar de nuevo» la vuelve a mostrar.'}
        </p>
      )}

      <Section title="Pasos" count={plugin.steps.length}>
        <StepList plugin={plugin} />
      </Section>
      {live && (
        <Section title="Tools" count={plugin.tools.length}>
          <CodeList label={`Tools de ${plugin.id}`} items={plugin.tools} />
        </Section>
      )}
      <Section title="Hooks y validadores" count={plugin.hooks.length}>
        <ul className="pl-list" aria-label={`Hooks de ${plugin.id}`}>
          {plugin.hooks.map((h) => (
            <li key={`${h.kind}:${h.name}`}>
              <code>{h.name}</code> <span className="pl-badge">{describeHookKind(h.kind)}</span>
              {h.description && <span className="muted"> {h.description}</span>}
            </li>
          ))}
        </ul>
      </Section>
      <Section title="Tipos de respuesta" count={plugin.responseTypes.length}>
        <CodeList label={`Tipos de respuesta de ${plugin.id}`} items={plugin.responseTypes} />
      </Section>
      <Section title="Objetos de script" count={scriptObjects.length}>
        <ul className="pl-list" aria-label={`Objetos de script de ${plugin.id}`}>
          {scriptObjects.map((o) => (
            <li key={o.name} title={o.type}>
              <code>host.{o.name}</code>
              {o.methods.length > 0 && <span>: {o.methods.join(', ')}</span>}
              {o.description && <span className="muted"> {o.description}</span>}
            </li>
          ))}
        </ul>
      </Section>
      <Section title="Librerías JS" count={scriptLibraries.length}>
        <CodeList label={`Librerías JS de ${plugin.id}`} items={scriptLibraries} />
      </Section>
      {plugin.hasTemplates && (
        <Section title="Plantillas" count={null}>
          <p>Aporta plantillas de prompts: se buscan después de la carpeta <code>prompts/</code> del propio paquete.</p>
        </Section>
      )}
      {hasConfig && (
        <Section title="Configuración" count={null}>
          <p className="muted">
            Sección <code>Plugins.{plugin.id}</code> de <code>config.json</code>
            {plugin.rootSections.length > 0 && (
              <>
                ; sube a la raíz: <code>{plugin.rootSections.join(', ')}</code>
              </>
            )}
            . Los campos secretos se muestran enmascarados.
          </p>
          <SchemaTree schema={plugin.configurationSchema!} />
        </Section>
      )}
      {plugin.extension && plugin.extension.registered.length > 0 && <ExtensionInfoSection plugin={plugin} extension={plugin.extension} />}
      <Section title="Avisos y notas" count={plugin.warnings.length + notes.length}>
        {plugin.warnings.length > 0 && (
          <ul className="pl-warnings" aria-label={`Avisos de ${plugin.id}`}>
            {plugin.warnings.map((w, i) => (
              <li key={`${w.code}:${i}`} data-code={w.code}>
                <strong>{describeProblemCode(w.code)}</strong> <code>{w.code}</code>
                {w.message && <span> — {w.message}</span>}
              </li>
            ))}
          </ul>
        )}
        {notes.length > 0 && (
          <ul className="muted pl-list" aria-label={`Notas de ${plugin.id}`}>
            {notes.map((n, i) => (
              <li key={i}>{n}</li>
            ))}
          </ul>
        )}
      </Section>
    </li>
  );
}

/** Lo que declara `Info()` frente a lo que `Register` registró de verdad; la diferencia (si la hay) se marca. */
function ExtensionInfoSection({ plugin, extension }: { plugin: PluginDto; extension: PluginExtensionDto }) {
  const label = (e: ExtensionEntryDto) => `${KIND_TEXT[e.kind] ?? e.kind}: ${e.name || e.type || ''}`;
  const matches = extension.missing.length === 0 && extension.extra.length === 0;
  return (
    <Section title="Info() y registro" count={null}>
      <p className={matches ? 'muted' : 'pl-warning'} role={matches ? undefined : 'status'} data-testid="info-summary">
        {matches
          ? `Info() declara ${extension.declared.length} elemento(s) y Register registró lo mismo.`
          : 'Info() no coincide con lo que Register registró: se usa lo registrado de verdad.'}
      </p>
      {extension.missing.length > 0 && (
        <>
          <h4>Declarado y no registrado</h4>
          <ul className="pl-list" aria-label={`Declarado y no registrado por ${plugin.id}`}>
            {extension.missing.map((e, i) => (
              <li key={`${e.kind}:${e.name}:${e.type}:${i}`}>{label(e)}</li>
            ))}
          </ul>
        </>
      )}
      {extension.extra.length > 0 && (
        <>
          <h4>Registrado y no declarado</h4>
          <ul className="pl-list" aria-label={`Registrado y no declarado por ${plugin.id}`}>
            {extension.extra.map((e, i) => (
              <li key={`${e.kind}:${e.name}:${e.type}:${i}`}>{label(e)}</li>
            ))}
          </ul>
        </>
      )}
      <h4>Registrado ({extension.registered.length})</h4>
      <ul className="pl-list" aria-label={`Registrado por ${plugin.id}`}>
        {extension.registered.map((e, i) => (
          <li key={`${e.kind}:${e.name}:${e.type}:${i}`}>{label(e)}</li>
        ))}
      </ul>
    </Section>
  );
}

const KIND_TEXT: Record<string, string> = {
  step: 'Paso',
  tool: 'Tool',
  toolSource: 'Fuente de tools',
  hook: 'Hook',
  validator: 'Validador',
  resultValidator: 'Validador de resultado',
  responseType: 'Tipo de respuesta',
  templateSource: 'Plantillas',
  configuration: 'Configuración',
  rootSection: 'Sección raíz',
};

/** Una sección plegable; sin contenido (`count` 0) no se pinta. `count` null = no es una lista. */
function Section({ title, count, children }: { title: string; count: number | null; children: ReactNode }) {
  if (count === 0) return null;
  return (
    <details className="pl-section">
      <summary>
        {title}
        {count !== null && ` (${count})`}
      </summary>
      <div className="pl-section__body">{children}</div>
    </details>
  );
}

function CodeList({ label, items }: { label: string; items: string[] }) {
  return (
    <ul className="pl-chips" aria-label={label}>
      {items.map((item) => (
        <li key={item}>
          <code>{item}</code>
        </li>
      ))}
    </ul>
  );
}

/** Los pasos (tag y tipo) con su descripción del catálogo y si ya están en la paleta. */
function StepList({ plugin }: { plugin: PluginDto }) {
  const { byTag } = useCatalog();
  return (
    <ul className="pl-steps" aria-label={`Steps de ${plugin.id}`}>
      {plugin.steps.map(({ tag, type }) => {
        const step = byTag[tag];
        return (
          <li key={tag}>
            <code>{tag}</code>
            {type && type !== tag && <span className="muted pl-steps__type">{type}</span>}
            {step ? (
              <>
                {step.description && <span className="pl-steps__text">{step.description}</span>}
                <span className="pl-badge pl-badge--ok" title="Está en el catálogo: aparece en la paleta del diseñador">
                  En la paleta
                </span>
              </>
            ) : (
              <span className="pl-steps__text muted">Aún no está en el catálogo{plugin.state === 'loaded' ? '' : ' (el plugin no está cargado)'}.</span>
            )}
          </li>
        );
      })}
    </ul>
  );
}
