// «Orígenes NuGet» y «Carpeta de caché» (§20.2): de dónde se descargan los paquetes que declaran los workflows y los plugins, y dónde
// se guardan. Son ajustes del usuario (`settings.json`): los comparten la web y el CLI. Los orígenes que llegan de la configuración del
// host o de una variable de entorno se listan sin poder editarse. Sin credenciales: los orígenes con autenticación no están soportados.
import { useCallback, useEffect, useState } from 'react';
import { ApiError } from '../../api/client';
import type { NugetCacheInfoDto, NugetSettingsDto, NugetSourceEntryDto, NugetSourceProbeDto } from '../../api/types';
import { Button, Field, useToast } from '../../shared/ui';
import { requestPluginInstall } from '../../shared/pluginInstall';
import { errorMessage, useApi, usePlugins } from '../../state';
import { AddPluginButton } from '../plugins';
import { formatBytes, sameEntries } from './settingsModel';

const ORIGIN_TEXT = { appsettings: 'configuración del host', env: 'variable de entorno', settings: 'ajustes' } as const;

export function NugetSettingsPanel({ onClose }: { onClose?: () => void } = {}) {
  const api = useApi();
  const { list } = usePlugins();
  const { show } = useToast();
  const [state, setState] = useState<NugetSettingsDto | null>(null);
  const [rows, setRows] = useState<NugetSourceEntryDto[]>([]);
  const [cache, setCache] = useState('');
  const [problems, setProblems] = useState<string[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [probes, setProbes] = useState<Record<number, NugetSourceProbeDto | 'busy'>>({});
  const [size, setSize] = useState<NugetCacheInfoDto | null>(null);
  /** Carpetas registradas como origen que no existen (o no se pueden leer): «Probar» de todas al abrir. */
  const [missing, setMissing] = useState<Record<string, string>>({});

  const adopt = useCallback((next: NugetSettingsDto) => {
    setState(next);
    setRows(next.entries.filter((e) => e.editable).map(({ name, source, enabled }) => ({ name, source, enabled })));
    setCache(next.cacheSetting ?? '');
    setProbes({});
  }, []);

  // Aviso por cada carpeta registrada (y activa) que no existe: una instalación que dependa de ella fallaría con «no se encontró».
  const entries = state?.entries;
  useEffect(() => {
    if (!entries) return;
    let alive = true;
    const folders = entries.filter((e) => e.enabled && !/^https?:\/\//i.test(e.source)).map((e) => e.source);
    void Promise.all(
      folders.map((source) =>
        api.testNugetSource(source).then(
          (probe) => [source, probe.ok ? null : probe.message] as const,
          () => [source, null] as const,
        ),
      ),
    ).then((found) => alive && setMissing(Object.fromEntries(found.filter((x): x is readonly [string, string] => x[1] !== null))));
    return () => {
      alive = false;
    };
  }, [api, entries]);

  useEffect(() => {
    let alive = true;
    api.getNugetSettings().then(
      (next) => alive && adopt(next),
      (e: unknown) => alive && setError(errorMessage(e)),
    );
    return () => {
      alive = false;
    };
  }, [api, adopt]);

  const stored = state?.entries.filter((e) => e.editable).map(({ name, source, enabled }) => ({ name, source, enabled })) ?? [];
  const dirty = state !== null && (!sameEntries(rows, stored) || cache.trim() !== (state.cacheSetting ?? ''));
  const readOnly = state?.entries.filter((e) => !e.editable) ?? [];
  const cacheLocked = state?.cacheOrigin === 'appsettings';

  const patch = (index: number, change: Partial<NugetSourceEntryDto>) => setRows((all) => all.map((r, i) => (i === index ? { ...r, ...change } : r)));

  const save = async () => {
    setBusy(true);
    setProblems([]);
    setError(null);
    try {
      adopt(await api.saveNugetSettings({ sources: rows, cacheDirectory: cacheLocked ? null : cache.trim() || null }));
      setSize(null);
      show('Ajustes NuGet guardados y aplicados.', 'success');
    } catch (e) {
      if (e instanceof ApiError && e.code === 'invalid_nuget_settings') setProblems(e.body.problems ?? [e.message]);
      else setError(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  const probe = async (index: number) => {
    const source = rows[index]?.source.trim() ?? '';
    setProbes((all) => ({ ...all, [index]: 'busy' }));
    try {
      const result = await api.testNugetSource(source);
      setProbes((all) => ({ ...all, [index]: result }));
    } catch (e) {
      setProbes((all) => ({ ...all, [index]: { ok: false, kind: 'folder', message: errorMessage(e) } }));
    }
  };

  const measure = async () => {
    try {
      setSize(await api.getNugetCache());
    } catch (e) {
      setError(errorMessage(e));
    }
  };

  return (
    <section className="set-section" aria-label="Orígenes NuGet">
      <h3>Orígenes NuGet</h3>
      <p className="muted">
        De dónde se descargan los paquetes NuGet que declaran los workflows y los plugins: una carpeta local con <code>.nupkg</code> o una URL <code>https://…/index.json</code>.
        Se guardan en tus ajustes de usuario (los usan también la línea de comandos y otros workspaces). No se admiten orígenes con usuario y contraseña. Sin ningún origen solo
        se usa lo que ya esté en la caché.
      </p>
      {error && (
        <p role="alert" className="inspector-warning">
          {error}
        </p>
      )}
      <ul className="set-rows" aria-label="Orígenes de solo lectura">
        <li className="set-row set-row--readonly set-row--repository">
          <span>Repositorio local</span>
          <code>{list?.repositoryDirectory ?? '…'}</code>
          <span className="set-origin">plugins (siempre activo)</span>
          <span className="set-row__action">
            <AddPluginButton
              size="sm"
              onInstall={(id, version, sha512) => {
                onClose?.();
                requestPluginInstall(id, version, sha512);
              }}
            />
          </span>
        </li>
        {readOnly.map((entry) => (
          <li key={entry.source} className="set-row set-row--readonly">
            <span>{entry.name}</span>
            <code>{entry.source}</code>
            <span className="set-origin">{ORIGIN_TEXT[entry.origin]}</span>
            <span />
          </li>
        ))}
      </ul>
      {Object.entries(missing).map(([source, message]) => (
        <p key={source} className="set-missing" role="status">
          La carpeta <code>{source}</code> está registrada como origen pero no se puede usar: {message}
        </p>
      ))}
      <ul className="set-rows" aria-label="Orígenes editables">
        {rows.map((row, index) => {
          const result = probes[index];
          return (
            <li key={index} className="set-row">
              <input type="checkbox" aria-label={`Origen ${index + 1} activo`} checked={row.enabled} onChange={(e) => patch(index, { enabled: e.target.checked })} />
              <input type="text" aria-label={`Nombre del origen ${index + 1}`} placeholder="interno" value={row.name} onChange={(e) => patch(index, { name: e.target.value })} />
              <input
                type="text"
                aria-label={`Carpeta o URL del origen ${index + 1}`}
                placeholder="C:\feeds\interno  o  https://…/index.json"
                spellCheck={false}
                value={row.source}
                onChange={(e) => patch(index, { source: e.target.value })}
              />
              <Button size="sm" onClick={() => void probe(index)} busy={result === 'busy'} disabled={row.source.trim() === ''} aria-label={`Probar el origen ${index + 1}`}>
                Probar
              </Button>
              <Button size="sm" onClick={() => setRows((all) => all.filter((_, i) => i !== index))} aria-label={`Quitar el origen ${index + 1}`}>
                Quitar
              </Button>
              {result && result !== 'busy' && (
                <span className={result.ok ? 'set-probe' : 'set-probe set-probe--bad'} role="status">
                  {result.ok ? 'Correcto: ' : 'Falla: '}
                  {result.message}
                </span>
              )}
            </li>
          );
        })}
      </ul>
      <div className="set-actions">
        <Button onClick={() => setRows((all) => [...all, { name: '', source: '', enabled: true }])}>Añadir origen</Button>
      </div>

      <h3>Carpeta de caché</h3>
      <Field
        label="Carpeta de caché"
        hint={
          cacheLocked
            ? 'La fija la configuración del host (WorkflowDesigner:NuGetCacheDirectory): no se edita aquí.'
            : `Ruta absoluta. Vacío = la de por defecto. En uso: ${state?.cacheDirectory ?? '…'}`
        }
      >
        {(control) => (
          <input
            {...control}
            type="text"
            spellCheck={false}
            value={cacheLocked ? (state?.cacheDirectory ?? '') : cache}
            disabled={cacheLocked}
            placeholder={state?.cacheDirectory ?? ''}
            onChange={(e) => setCache(e.target.value)}
          />
        )}
      </Field>
      <div className="set-actions">
        <Button onClick={() => void measure()}>Ver tamaño</Button>
        {size && (
          <span role="status">
            {size.exists ? `${size.packages} paquete(s), ${size.files} fichero(s), ${formatBytes(size.bytes)}` : 'La carpeta todavía no existe (no se ha restaurado nada).'}
          </span>
        )}
      </div>

      {problems.length > 0 && (
        <div role="alert">
          <ul className="set-problems" aria-label="Problemas">
            {problems.map((problem) => (
              <li key={problem}>{problem}</li>
            ))}
          </ul>
        </div>
      )}
      <div className="set-actions">
        <Button variant="primary" onClick={() => void save()} busy={busy} disabled={!dirty}>
          Guardar ajustes
        </Button>
      </div>
      {state && (
        <p className="muted">
          Fichero de ajustes: <code>{state.settingsFile}</code>. Los cambios se aplican enseguida a este backend; los plugins ya cargados siguen con lo que leyeron al arrancar.
        </p>
      )}
    </section>
  );
}
