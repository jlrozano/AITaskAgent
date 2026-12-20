// «Aplicar configuración…» (RF-11, RF-12): elegir una configuración de la biblioteca y reemplazar o combinar con la del paquete
// abierto, con confirmación. El resultado (conflictos al combinar, claves a reintroducir, avisos) se enseña al terminar. Aplicar
// escribe la copia de trabajo: el paquete queda «sin guardar» hasta Guardar.
import { useEffect, useState } from 'react';
import type { ApplyConfigResultDto, ApplyMode, ConfigSectionDto } from '../../api/types';
import { Button, Dialog, Field, useToast } from '../../shared/ui';
import { errorMessage, useApi, useEnvironment, useLibraryConfigs, usePackages, useSecrets } from '../../state';
import { MODE_TEXT, conflictLabel } from './libraryModel';

type Step = 'choose' | 'confirm' | 'done';

export function ApplyConfigDialog({ onClose }: { onClose: () => void }) {
  const api = useApi();
  const { current, list, flushDrafts, noteChange, refreshTrust } = usePackages();
  const { reload } = useEnvironment();
  const { withUnlock } = useSecrets();
  const { show } = useToast();
  const { items, loading, error } = useLibraryConfigs();
  const [name, setName] = useState('');
  const [origin, setOrigin] = useState<'library' | 'package'>('library');
  const [fromId, setFromId] = useState('');
  const [mode, setMode] = useState<ApplyMode>('replace');
  const [step, setStep] = useState<Step>('choose');
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  const [result, setResult] = useState<ApplyConfigResultDto | null>(null);
  // Qué importar (§20.1): las secciones que tiene el origen, todas marcadas al elegirlo.
  const [sections, setSections] = useState<ConfigSectionDto[] | null>(null);
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const sources = list.filter((p) => p.id && p.id !== current?.id && !p.problems?.length);
  const fromChosen = fromId || sources[0]?.id || '';
  const fromName = sources.find((p) => p.id === fromChosen)?.name ?? '';
  const chosen = origin === 'package' ? fromChosen : name || items[0]?.name || '';
  const chosenLabel = origin === 'package' ? fromName : chosen;
  const allSelected = sections !== null && sections.every((section) => selected.has(section.id));
  const nothingSelected = sections !== null && sections.length > 0 && selected.size === 0;

  useEffect(() => {
    if (!chosen) {
      setSections(null);
      return;
    }
    let cancelled = false;
    setSections(null);
    (origin === 'package' ? api.getPackageConfigSections(chosen) : api.getLibraryConfigSections(chosen)).then(
      (found) => {
        if (cancelled) return;
        setSections(found);
        setSelected(new Set(found.map((section) => section.id)));
      },
      // Un servidor anterior no lista las secciones: se importa todo, como antes.
      () => !cancelled && setSections(null),
    );
    return () => {
      cancelled = true;
    };
  }, [api, origin, chosen]);

  const toggle = (id: string) =>
    setSelected((current) => {
      const next = new Set(current);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return next;
    });

  // Todo marcado = la configuración entera (en «Reemplazar» deja el paquete igual al origen); solo un subconjunto va como `sections`.
  const sectionsPart = sections && !allSelected ? { sections: sections.filter((section) => selected.has(section.id)).map((section) => section.id) } : {};

  const apply = async () => {
    if (!current || !chosen) return;
    setBusy(true);
    setFailure(null);
    try {
      // Aplicar reescribe el config.json de la copia de trabajo: los borradores del panel se envían antes, no se pisan.
      if (!(await flushDrafts())) {
        setFailure('Corrige y guarda antes los cambios pendientes de la configuración.');
        setStep('choose');
        return;
      }
      const applied = await withUnlock(() =>
        origin === 'package'
          ? api.importConfigFromPackage({ package: current.id, fromPackage: chosen, mode, ...sectionsPart })
          : api.applyLibraryConfig(chosen, { package: current.id, mode, ...sectionsPart }),
      );
      noteChange();
      // Aplicar no registra confianza: si la configuración trae MCP o carpetas, el paquete pasa a pedirla antes de ejecutarse.
      await refreshTrust();
      await reload();
      setResult(applied);
      setStep('done');
    } catch (e) {
      setFailure(errorMessage(e));
      show(errorMessage(e), 'error');
    } finally {
      setBusy(false);
    }
  };

  const footer =
    step === 'choose' ? (
      <>
        <Button onClick={onClose}>Cancelar</Button>
        <Button variant="primary" disabled={!chosen || nothingSelected} onClick={() => setStep('confirm')}>
          Aplicar…
        </Button>
      </>
    ) : step === 'confirm' ? (
      <>
        <Button onClick={() => setStep('choose')} disabled={busy}>
          Volver
        </Button>
        <Button variant={mode === 'replace' ? 'danger' : 'primary'} busy={busy} onClick={() => void apply()}>
          Confirmar y aplicar
        </Button>
      </>
    ) : (
      <Button variant="primary" onClick={onClose}>
        Cerrar
      </Button>
    );

  return (
    <Dialog open title="Aplicar configuración" onClose={onClose} footer={footer}>
      {step === 'choose' && (
        <div className="lib-apply">
          <fieldset>
            <legend>De dónde viene</legend>
            <label className="lib-apply__mode">
              <input type="radio" name="apply-origin" checked={origin === 'library'} onChange={() => setOrigin('library')} />
              <span>Biblioteca</span>
            </label>
            <label className="lib-apply__mode">
              <input
                type="radio"
                name="apply-origin"
                checked={origin === 'package'}
                onChange={() => {
                  setOrigin('package');
                  setMode('merge');
                }}
              />
              <span>Otro paquete</span>
              <small>Importa proveedores, perfiles y el resto de la configuración de otro paquete del workspace, sin teclearlos otra vez. Las claves viajan cifradas, nunca en claro.</small>
            </label>
          </fieldset>
          {error && origin === 'library' && <p role="alert">{error}</p>}
          {origin === 'package' ? (
            sources.length === 0 ? (
              <p className="muted">No hay otros paquetes en el workspace.</p>
            ) : (
              <Field label="Paquete de origen">
                {(control) => (
                  <select {...control} value={fromChosen} onChange={(e) => setFromId(e.target.value)}>
                    {sources.map((p) => (
                      <option key={p.id} value={p.id}>
                        {p.name}
                        {p.hasSecrets ? ' (con claves)' : ''}
                      </option>
                    ))}
                  </select>
                )}
              </Field>
            )
          ) : !loading && !error && items.length === 0 ? (
            <p className="muted">La biblioteca no tiene configuraciones: guarda una con «Guardar como configuración…».</p>
          ) : (
            <>
              <Field label="Configuración de la biblioteca">
                {(control) => (
                  <select {...control} value={chosen} onChange={(e) => setName(e.target.value)}>
                    {items.map((item) => (
                      <option key={item.name} value={item.name}>
                        {item.name}
                        {item.hasSecrets ? ' (con claves)' : ''}
                      </option>
                    ))}
                  </select>
                )}
              </Field>
            </>
          )}
          {chosen && sections !== null && sections.length > 0 && (
            <fieldset aria-label="Qué importar">
              <legend>Qué importar</legend>
              <div className="lib-apply__sections-actions">
                <Button size="sm" variant="ghost" onClick={() => setSelected(new Set(sections.map((section) => section.id)))}>
                  Todo
                </Button>
                <Button size="sm" variant="ghost" onClick={() => setSelected(new Set())}>
                  Nada
                </Button>
              </div>
              {sections.map((section) => (
                <label key={section.id} className="lib-apply__mode">
                  <input type="checkbox" checked={selected.has(section.id)} onChange={() => toggle(section.id)} />
                  <span>
                    {section.label}
                    {section.names.length > 1 || (section.names.length === 1 && section.count > 1) ? ` (${section.count})` : ''}
                  </span>
                  {section.names.length > 0 && !section.id.startsWith('plugins:') && <small>{section.names.join(', ')}</small>}
                </label>
              ))}
              {nothingSelected && <small role="alert">Marca al menos una sección.</small>}
            </fieldset>
          )}
          {(origin === 'package' ? sources.length > 0 : !loading && !error && items.length > 0) && (
            <fieldset>
              <legend>Cómo aplicarla</legend>
              {(['replace', 'merge'] as const).map((m) => (
                <label key={m} className="lib-apply__mode">
                  <input type="radio" name="apply-mode" checked={mode === m} onChange={() => setMode(m)} />
                  <span>{MODE_TEXT[m].title}</span>
                  <small>{MODE_TEXT[m].detail}</small>
                </label>
              ))}
            </fieldset>
          )}
          {failure && <p role="alert">{failure}</p>}
        </div>
      )}
      {step === 'confirm' && (
        <div className="lib-apply">
          <p>
            Vas a <strong>{MODE_TEXT[mode].title.toLowerCase()}</strong> la configuración de «{current?.name}» con {origin === 'package' ? 'la del paquete ' : ''}«{chosenLabel}».
          </p>
          <p>{mode === 'replace' && sectionsPart.sections ? 'Solo se reemplazan las secciones marcadas; el resto del paquete no cambia.' : MODE_TEXT[mode].detail}</p>
          {sectionsPart.sections && sections && (
            <p>
              Secciones: <strong>{sections.filter((section) => selected.has(section.id)).map((section) => section.label).join(', ')}</strong>.
            </p>
          )}
          <p className="muted">No hay deshacer: el cambio queda sin guardar en el paquete hasta que pulses Guardar, y puedes descartarlo cerrando el paquete sin guardar.</p>
          {failure && <p role="alert">{failure}</p>}
        </div>
      )}
      {step === 'done' && result && (
        <div className="lib-result">
          <p>
            Configuración «{chosenLabel}» aplicada ({MODE_TEXT[mode].title.toLowerCase()}). Falta guardar el paquete (Ctrl+S).
          </p>
          {result.conflicts.length > 0 && (
            <>
              <h3>Conflictos: se conservó lo del paquete</h3>
              <ul aria-label="Conflictos">
                {result.conflicts.map((c) => (
                  <li key={`${c.kind}:${c.name}`}>{conflictLabel(c)}</li>
                ))}
              </ul>
            </>
          )}
          {result.reenter.length > 0 && (
            <>
              <h3>Claves a reintroducir</h3>
              <p>No descifran con la contraseña maestra actual (se cifraron con otra o en otro equipo). Vuelve a escribirlas en Proveedores:</p>
              <ul aria-label="Claves a reintroducir">
                {result.reenter.map((r) => (
                  <li key={r}>{r}</li>
                ))}
              </ul>
            </>
          )}
          {result.warnings.length > 0 && (
            <>
              <h3>Avisos</h3>
              <ul aria-label="Avisos">
                {result.warnings.map((w) => (
                  <li key={w}>{w}</li>
                ))}
              </ul>
            </>
          )}
          {result.conflicts.length === 0 && result.reenter.length === 0 && result.warnings.length === 0 && <p className="muted">Sin conflictos ni claves que reintroducir.</p>}
        </div>
      )}
    </Dialog>
  );
}
