// Vista `#/installed` «Plugins instalados»: una sola lista de todo lo global que aporta pasos, tools, hooks, plantillas y configuración al
// diseñador, sin necesitar un paquete abierto. Cada plugin dice su origen (Carpeta / NuGet), su estado, su carpeta y su hash, y se instala en
// dos pasos (mostrar, confiar). Contrato: architecture.md §25.9.
import { useEffect, useState, type FormEvent } from 'react';
import { requestOpenAppSettings } from '../../shared/appSettings';
import { onPluginInstallRequest, takePluginInstallRequest } from '../../shared/pluginInstall';
import { Button, ConfirmDialog, Field } from '../../shared/ui';
import { useInstalledSummary, usePlugins } from '../../state';
import '../environment/environment.css';
import './plugins.css';
import { AddPluginButton } from './AddPluginButton';
import { PluginCard } from './PluginCard';
import { PluginLoadResult } from './PluginLoadResult';
import { PluginTrustDialog } from './PluginTrustDialog';
import { RepositoryList } from './RepositoryList';
import { WhereInstalled } from './WhereInstalled';
import { describeProblemCode, pendingFor, problemLine, sortPlugins, validatePluginId, validatePluginVersion } from './pluginModel';
import { usePluginFlow } from './usePluginFlow';

export function PluginsView() {
  const { list, loading, error } = usePlugins();
  const summary = useInstalledSummary();
  const flow = usePluginFlow();
  const [id, setId] = useState('');
  const [version, setVersion] = useState('');
  const [touched, setTouched] = useState(false);

  const { start } = flow;
  // Una petición de instalar hecha fuera de esta vista (Ajustes → «Añadir plugin…»): se recoge al montar o cuando llega.
  useEffect(() => {
    const take = () => {
      const request = takePluginInstallRequest();
      if (request) void start({ origin: 'nuget', id: request.id, version: request.version }, request.sha512);
    };
    take();
    return onPluginInstallRequest(take);
  }, [start]);

  const plugins = sortPlugins(list?.plugins ?? []);
  // «No aprobado» de un plugin que está pendiente ya se explica en su tarjeta, y un error que la tarjeta ya cuenta no se repite aquí.
  const problems = (list?.problems ?? []).filter(
    (p) =>
      p.code !== 'not-approved' &&
      !plugins.some((x) => x.state === 'error' && x.id === p.id && x.error?.code === p.code),
  );
  const idError = validatePluginId(id, !touched);
  const versionError = validatePluginVersion(version, !touched);

  function submit(event: FormEvent) {
    event.preventDefault();
    setTouched(true);
    if (validatePluginId(id) || validatePluginVersion(version)) return;
    void flow.start({ origin: 'nuget', id: id.trim(), version: version.trim() });
  }

  if (loading && !list) return <p className="muted pl-view">Cargando plugins…</p>;
  if (error && !list) return <p role="alert" className="pl-view">{error}</p>;

  const installFromRepository = (pluginId: string, pluginVersion: string, sha512?: string) => void flow.start({ origin: 'nuget', id: pluginId, version: pluginVersion }, sha512);

  return (
    <div className="pl-view">
      <h2>Plugins instalados</h2>
      <p className="muted" role="status">
        {summary.plugins} plugin{summary.plugins === 1 ? '' : 's'}
        {summary.attention > 0 ? ` · ${summary.attention} con problemas, pendientes de confianza o a la espera de reinicio` : ''}. Sus pasos están en la paleta del diseñador.
      </p>
      {error && <p role="alert">{error}</p>}
      {list?.restartRequired && (
        <p className="pl-warning" role="status">
          Hay cambios que solo se aplican al reiniciar el backend.
        </p>
      )}
      {list?.offline && (
        <p className="pl-warning" role="status">
          No hay orígenes NuGet remotos: solo se instala lo que esté en el repositorio local, en las carpetas configuradas o en la caché.{' '}
          <Button size="sm" variant="ghost" onClick={requestOpenAppSettings}>
            Ajustes → Orígenes NuGet
          </Button>
        </p>
      )}
      {problems.length > 0 && (
        <div className="pl-problems-block" role="alert" aria-label="Problemas de los plugins">
          <h3>Problemas ({problems.length})</h3>
          <ul>
            {problems.map((p, i) => (
              <li key={`${p.id ?? ''}:${p.code}:${p.step ?? ''}:${i}`} data-code={p.code}>
                {problemLine(p)}
                {p.folder && (
                  <>
                    {' '}
                    <code>{p.folder}</code>
                  </>
                )}
              </li>
            ))}
          </ul>
        </div>
      )}

      <section className="pl-section-block" aria-label="Instalar un plugin">
        <h3>Instalar un plugin</h3>
        <p className="muted">
          Un plugin aporta pasos, tools, hooks, plantillas y configuración sin reiniciar el backend. Instalar ejecuta código ajeno dentro del backend: antes de cargarlo se te
          muestra qué es y tienes que confiar en ello. Quitar o actualizar un plugin cargado exige reiniciar el backend.
        </p>
        <form className="pl-form" onSubmit={submit} noValidate>
          <Field label="Id del paquete NuGet" error={touched ? idError : null}>
            {(control) => (
              <input {...control} type="text" value={id} placeholder="Acme.Steps" autoComplete="off" spellCheck={false} onChange={(e) => setId(e.target.value)} />
            )}
          </Field>
          <Field label="Versión" hint="Exacta (1.2.0) o un rango ([1.0,2.0)); sin comodines." error={touched ? versionError : null}>
            {(control) => (
              <input {...control} type="text" value={version} placeholder="1.2.0" autoComplete="off" spellCheck={false} onChange={(e) => setVersion(e.target.value)} />
            )}
          </Field>
          <Button type="submit" variant="primary" busy={flow.busy}>
            Instalar
          </Button>
          <span className="pl-form__sep muted">o</span>
          <AddPluginButton onInstall={installFromRepository} />
          <Button busy={flow.busy} onClick={() => void flow.rescan()} title="Vuelve a mirar las carpetas de plugins: lo nuevo queda pendiente de confianza">
            Buscar de nuevo en las carpetas
          </Button>
        </form>
        {flow.formProblems.length > 0 && (
          <ul className="pl-problems" role="alert" aria-label="El servidor rechazó la petición">
            {flow.formProblems.map((m, i) => (
              <li key={i}>{m}</li>
            ))}
          </ul>
        )}
        {flow.failure && (
          <div className="pl-failure" role="alert">
            <p>
              <strong>No se instaló.</strong> {flow.failure.message}
            </p>
            {flow.failure.report && flow.failure.report.problems.length > 0 && (
              <ul>
                {flow.failure.report.problems.map((p, i) => (
                  <li key={`${p.code}:${i}`} data-code={p.code}>
                    {describeProblemCode(p.code)} <code>{p.code}</code>
                  </li>
                ))}
              </ul>
            )}
          </div>
        )}
        {flow.result && <PluginLoadResult report={flow.result.report} restartRequired={flow.result.restartRequired} onClose={flow.closeResult} />}
      </section>

      <section className="pl-section-block" aria-label="Plugins instalados">
        <h3>Plugins ({plugins.length})</h3>
        {plugins.length === 0 && <p className="muted">No hay plugins. Instala uno de NuGet, añade un .nupkg o pon una carpeta en una de las rutas de «Dónde se instalan».</p>}
        <ul className="pl-list-cards">
          {plugins.map((plugin) => (
            <PluginCard
              key={`${plugin.origin}:${plugin.folder ?? plugin.id}`}
              plugin={plugin}
              pending={pendingFor(plugin, list?.pending ?? [])}
              busy={flow.busy}
              onReview={flow.openReview}
              onRemove={flow.askRemove}
            />
          ))}
        </ul>
      </section>

      <RepositoryList onInstall={installFromRepository} />
      <WhereInstalled list={list} />

      <PluginTrustDialog
        request={flow.review?.pending ?? null}
        stale={flow.review?.stale ?? null}
        busy={flow.busy}
        error={flow.reviewError}
        onTrust={() => void flow.trust()}
        onCancel={flow.cancelReview}
      />
      <ConfirmDialog open={flow.removing !== null} title="Quitar plugin" confirmLabel="Quitar" danger onConfirm={() => void flow.confirmRemove()} onClose={() => flow.askRemove(null)}>
        <p>
          Se quita <strong>{flow.removing?.id}</strong> {flow.removing?.version} de la lista.
        </p>
        <p className="pl-warning">
          Hace falta reiniciar el backend: sus pasos siguen cargados en el proceso hasta entonces, y los workflows que los usen no se podrán abrir después.
        </p>
      </ConfirmDialog>
    </div>
  );
}
