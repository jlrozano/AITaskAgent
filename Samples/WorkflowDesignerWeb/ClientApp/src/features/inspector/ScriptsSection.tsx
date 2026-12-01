// «Librerías JS» y «Funciones del host» del paquete (§18): `scripts/<name>.js` son las librerías que un ScriptStep carga con `require` tras declararlas en
// `uses`, y la petición de funciones del host (`manifest.requires.hostFunctions`) es lo que el paquete le pide al servidor (el servidor decide, y solo a una
// ejecución de confianza). Cada cambio se guarda en el paquete al pulsar el botón (como un schema o un prompt: el servidor actualiza el zip con esa entrada).
// Una librería también puede exportar validadores (`js:<librería>.<función>`, §18.7): su editor completa `args.` y los esqueletos `validator js`. Los
// métodos de los objetos de script de un plugin (`object`) no se piden: los concede el plugin, así que no salen en la petición.
import { useCallback, useEffect, useMemo, useState } from 'react';
import { Button, useToast } from '../../shared/ui';
import { errorMessage, useApi, useJsValidatorSnippets, usePackages, useScripts, useValidation } from '../../state';
import { CodeEditor, scriptCompletionSource } from '../../shared/code';

const NAME = /^[A-Za-z0-9._-]+$/;

export function ScriptsSection() {
  const api = useApi();
  const { current, persisted, refreshTrust } = usePackages();
  const { libraries, hostFunctions, requested, refresh, error } = useScripts();
  const { remote } = useValidation();
  const jsSnippets = useJsValidatorSnippets();
  const { show } = useToast();
  const packageId = current?.id ?? null;
  const readOnly = current?.readOnly ?? false;
  const [selected, setSelected] = useState<string | null>(null);
  const [text, setText] = useState('');
  const [newName, setNewName] = useState('');
  const [busy, setBusy] = useState(false);
  const [asked, setAsked] = useState<string[]>(requested);

  useEffect(() => setAsked(requested), [requested]);
  const saved = useMemo(() => libraries.find((l) => l.name === selected)?.text ?? '', [libraries, selected]);
  useEffect(() => setText(saved), [saved, selected]);

  const run = useCallback(
    async (action: () => Promise<unknown>, message: string) => {
      setBusy(true);
      try {
        await persisted(action);
        refresh();
        void refreshTrust();
        show(message, 'success');
      } catch (e) {
        show(errorMessage(e), 'error');
      } finally {
        setBusy(false);
      }
    },
    [persisted, refresh, refreshTrust, show],
  );

  // Una librería ve los globales del worker menos `input`, más `module`/`exports`, y `require` de las otras librerías del paquete; para escribir
  // validadores JS, `args` (miembros del servidor; el de validators, que es el más completo) y los esqueletos `validator js` / `resultValidator js`.
  const libraryCompletions = useMemo(
    () => [
      scriptCompletionSource({
        library: true,
        libraries: libraries.map((l) => l.name).filter((n) => n !== selected),
        hostFunctions,
        validatorMembers: (jsSnippets.find((s) => s.kind === 'stepValidator') ?? jsSnippets[0])?.members ?? [],
        validatorSnippets: jsSnippets,
      }),
    ],
    [libraries, selected, hostFunctions, jsSnippets],
  );
  // Los métodos de objetos de script los concede el plugin: no se piden.
  const requestable = useMemo(() => hostFunctions.filter((f) => !f.object), [hostFunctions]);

  if (!packageId) return null;
  const dirty = selected !== null && text !== saved;
  const diagnostics = (remote ?? []).filter((d) => selected !== null && d.file === `scripts/${selected}.js`);
  const libraryDiagnostics = diagnostics.filter((d) => d.line !== undefined).map((d) => ({ line: d.line!, column: d.column, severity: 'error' as const, message: d.message }));
  const nameProblem = newName !== '' && (!NAME.test(newName) ? 'Solo letras, números, «.», «-» y «_».' : libraries.some((l) => l.name === newName) ? 'Ya existe una librería con ese nombre.' : null);
  const askedChanged = JSON.stringify([...asked].sort()) !== JSON.stringify([...requested].sort());

  const create = () => {
    if (newName === '' || nameProblem) return;
    const name = newName;
    void run(() => api.savePackageScript(packageId, name, '// Biblioteca: asigna a module.exports o a exports.\n'), `Librería «${name}» creada.`).then(() => {
      setSelected(name);
      setNewName('');
    });
  };

  return (
    <>
      <section aria-label="Librerías JS">
        <h4 className="inspector-subtitle">Librerías JS</h4>
        <p className="inspector-note">
          Código JavaScript del paquete (<code>scripts/&lt;nombre&gt;.js</code>) que un ScriptStep carga con <code>require(&apos;nombre&apos;)</code> tras listarlo en <code>uses</code>.
          Se ejecuta en el proceso aislado del script, sin acceso a ficheros ni red.
        </p>
        <p className="inspector-note">
          Una librería también puede exportar validadores, que un step usa como <code>js:&lt;librería&gt;.&lt;función&gt;</code> en <code>validators</code> o{' '}
          <code>resultValidators</code>. Escribe <code>validator js</code> en el editor para insertar el esqueleto con la cabecera de su parámetro.
        </p>
        {error && (
          <p className="inspector-warning" role="alert">
            {error}
          </p>
        )}
        <div className="inspector-actions">
          <select aria-label="Librería" value={selected !== null && libraries.some((l) => l.name === selected) ? selected : ''} onChange={(e) => setSelected(e.target.value === '' ? null : e.target.value)} disabled={libraries.length === 0}>
            <option value="">{libraries.length === 0 ? '(ninguna)' : 'Elige una librería'}</option>
            {libraries.map((l) => (
              <option key={l.name} value={l.name}>
                {l.name}
              </option>
            ))}
          </select>
          <input type="text" aria-label="Nombre de la nueva librería" placeholder="nueva-libreria" value={newName} disabled={readOnly} onChange={(e) => setNewName(e.target.value)} />
          <Button onClick={create} disabled={readOnly || newName === '' || nameProblem !== null || busy}>
            Añadir librería
          </Button>
        </div>
        {nameProblem && (
          <p className="inspector-warning" role="alert">
            {nameProblem}
          </p>
        )}
        {selected !== null && libraries.some((l) => l.name === selected) && (
          <>
            <CodeEditor
              aria-label={`Librería ${selected} (scripts/${selected}.js)`}
              language="javascript"
              rows={12}
              value={text}
              disabled={readOnly}
              placeholder="exports.miFuncion = function (x) { return x; };"
              onChange={setText}
              completions={libraryCompletions}
              diagnostics={libraryDiagnostics}
            />
            <div className="inspector-actions">
              <Button
                variant="primary"
                busy={busy}
                disabled={!dirty || readOnly || text === ''}
                onClick={() => void run(() => api.savePackageScript(packageId, selected, text), `Librería «${selected}» guardada en el paquete.`)}
              >
                Guardar librería
              </Button>
              <Button
                variant="ghost"
                disabled={readOnly || busy}
                onClick={() => void run(() => api.deletePackageScript(packageId, selected), `Librería «${selected}» eliminada del paquete.`).then(() => setSelected(null))}
              >
                Eliminar librería
              </Button>
              {dirty && <span className="muted"> Cambios sin guardar.</span>}
            </div>
            {diagnostics.length > 0 && (
              <ul className="inspector-errors csharp-diagnostics" aria-label={`Errores de la librería ${selected}`}>
                {diagnostics.map((d, i) => (
                  <li key={`${i}-${d.message}`} role="alert">
                    {d.line !== undefined ? `Línea ${d.line}: ` : ''}
                    {d.message}
                  </li>
                ))}
              </ul>
            )}
          </>
        )}
      </section>
      <section aria-label="Funciones del host">
        <h4 className="inspector-subtitle">Funciones del host</h4>
        <p className="inspector-note">
          Lo que los scripts del paquete le piden al servidor (<code>host.ns.fn(args)</code>). Por defecto no tienen ninguna: el paquete las pide aquí, cada step las lista en{' '}
          <code>allow</code> y el servidor las concede solo a una ejecución de confianza. Pedirlas hace que el paquete exija confirmación antes de ejecutarse.
        </p>
        {requestable.length === 0 && <p className="muted">Este servidor no ofrece funciones del host.</p>}
        <ul className="inspector-tools">
          {requestable.map((f) => (
            <li key={f.name} className="inspector-tools__item">
              <label>
                <input
                  type="checkbox"
                  aria-label={f.name}
                  checked={asked.includes(f.name)}
                  disabled={readOnly}
                  onChange={(e) => setAsked(e.target.checked ? [...asked, f.name] : asked.filter((n) => n !== f.name))}
                />{' '}
                <span className="inspector-tools__name">{f.name}</span>
              </label>
              {f.description && <span className="inspector-tools__desc"> {f.description}</span>}
              {!f.grantable && <span className="inspector-tools__desc"> (este servidor no la concede)</span>}
            </li>
          ))}
        </ul>
        <div className="inspector-actions">
          <Button
            variant="primary"
            busy={busy}
            disabled={!askedChanged || readOnly}
            onClick={() => void run(() => api.savePackageScriptHost(packageId, asked), 'Petición de funciones del host guardada en el paquete.')}
          >
            Guardar petición
          </Button>
          {askedChanged && <span className="muted"> Cambios sin guardar.</span>}
        </div>
      </section>
    </>
  );
}
