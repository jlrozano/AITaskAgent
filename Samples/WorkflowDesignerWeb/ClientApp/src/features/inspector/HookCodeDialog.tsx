// Diálogo de código de un hook o un validador (doble clic o «…» en un slot de la pestaña «Hooks»; «Crear stub» o «Código» en una lista de
// validadores). El lenguaje lo da el selector C# | JavaScript de la fila (o el nombre ya enlazado: `js:…` es JavaScript).
//   C#: los hooks y validadores de un paquete se declaran en su unidad, `csharp/shared.cs` (§15), con [Hook], [Validator] y [ResultValidator], y
//     se registran como `Clase.Método`. Uno de la unidad (o que la unidad declara aunque no compile) se edita posicionado en su método; uno de
//     otro origen (host, extensión, DI) enseña su firma y origen; uno libre abre ya el `shared.cs` completo con el stub insertado (sin guardar) y
//     editable desde el principio; el nombre del método renombra el stub insertado. Si la unidad ya tiene un stub de ese slot, se abre ese.
//   JavaScript: una función que exporta una librería del paquete (`scripts/<librería>.js`), enlazada como `js:<librería>.<función>` (§18.7,
//     §18.8). Igual que en C#: una libre abre la librería con la función ya añadida; una de un plugin o del host enseña su origen.
// A la derecha, la ayuda del slot o del validador (Markdown del servidor), visible por defecto («Ayuda» la oculta, F1 la muestra y enfoca).
// «Comprobar» compila el texto del editor sin guardarlo (y solo, 1 s después de dejar de escribir). Si el editor está bloqueado, un aviso arriba
// dice por qué y qué lo desbloquea (§14.7). Aceptar guarda (si hay cambios) y enlaza lo creado; Cancelar lo descarta todo.
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import type { CodeSnippetDto, HookSlotDto, JsonValue } from '../../api/types';
import {
  buildJsStub,
  buildStub,
  exportsFunction,
  findHookLine,
  findJsFunctionLine,
  findJsSlotStub,
  findSlotStub,
  firstParameterType,
  insertJsFunction,
  insertStub,
  isIdentifier,
  isJsIdentifier,
  isLibraryName,
  languageOfName,
  parseJsName,
  previewStub,
  renameJsFunction,
  renameMethod,
  stubBaseName,
  stubShape,
  suggestJsFunctionName,
  suggestMethodName,
  validatorStub,
  type HookLanguage,
} from '../../domain/hookStub';
import { Button, useToast } from '../../shared/ui';
import { CodeEditor, scriptCompletionSource, type CodeDiagnostic, type SchemaNode } from '../../shared/code';
import { errorMessage, useApi, useCodeSnippets, useCSharpCompletion, useHooks, usePackages, useScripts, useValidation } from '../../state';
import { isTrusted } from '../../state/packagesReducer';
import { EditDialog } from './grid/EditDialog';
import type { HookCodeDialogProps } from './grid/HooksGrid';
import { helpTopicOf } from './HookHelp';
import { CodeCheckPanel, CodeDialogLayout as Layout, CodeLockNotice, codeLockOf, editorMarkers, useCodeCheck, useDockedHelp, useReveal } from './HookCodeParts';
import './hookCode.css';

const SHARED = 'csharp/shared.cs';
const NEW_LIBRARY = '\u0000nueva';
const EDITOR_ROWS = 22;

export function HookCodeDialog(props: HookCodeDialogProps) {
  const language: HookLanguage = props.language ?? languageOfName(props.hookName);
  return language === 'javascript' ? <JsCodeDialog {...props} /> : <CSharpCodeDialog {...props} />;
}

/** Título del diálogo: el slot, el tipo de validador o el nombre enlazado. */
function titleOf({ slot, validatorKind, hookName }: HookCodeDialogProps, language: HookLanguage): string {
  const suffix = language === 'javascript' ? ' (JavaScript)' : ' (C#)';
  if (slot) return `Hook de ${slot.name}${suffix}`;
  if (validatorKind) return `${validatorKind === 'resultValidator' ? 'Validador de resultado' : 'Validador'}${suffix}`;
  return `Código de ${hookName ?? ''}`;
}

/** El texto del slot o del validador sobre el editor: su descripción y la firma que se escribe. */
function Hint({ slot, validatorKind, language }: { slot?: HookSlotDto; validatorKind?: string; language: HookLanguage }) {
  if (slot) {
    return (
      <p className="pgrid-dialog__hint">
        {slot.description ? `${slot.description} ` : ''}
        {language === 'csharp' ? <code>{slot.signature}</code> : <code>exports.función = function (args) {'{ … }'}</code>}
      </p>
    );
  }
  if (!validatorKind) return null;
  return (
    <p className="pgrid-dialog__hint">
      {language === 'csharp' ? (
        <>
          Método <code>[{validatorKind === 'resultValidator' ? 'ResultValidator' : 'Validator'}]</code> de <code>{SHARED}</code>: devuelve <code>(true, null)</code> o{' '}
          <code>(false, &quot;motivo&quot;)</code>.
        </>
      ) : (
        <>
          Función exportada por una librería del paquete: devuelve <code>true</code>, <code>false</code>, un texto con el motivo o <code>{'{ isValid, error }'}</code>.
        </>
      )}
    </p>
  );
}

/** El snippet del servidor de un validador en ese lenguaje (`GET /code/snippets`). */
function validatorSnippet(snippets: readonly CodeSnippetDto[], kind: HookCodeDialogProps['validatorKind'], language: HookLanguage): CodeSnippetDto | undefined {
  return kind ? snippets.find((s) => s.kind === kind && (s.language ?? 'csharp') === language) : undefined;
}

// ── C# ──────────────────────────────────────────────────────────────────────────────────────────────────────────────────

interface CreatedStub {
  /** Nombre registrado (`Clase.Método`). */
  hookName: string;
  /** Método tal como está en el texto ahora. */
  method: string;
  /** Ya estaba en la unidad: no se insertó nada. */
  existing: boolean;
}

function CSharpCodeDialog(props: HookCodeDialogProps) {
  const { slot, validatorKind, hookName, info, mixed = false, baseName, onBind, onClose } = props;
  const api = useApi();
  const { current, persisted, refreshTrust, ensureTrusted } = usePackages();
  const { diagnostics, refresh } = useHooks();
  const { remote } = useValidation();
  const snippets = useCodeSnippets();
  const { show } = useToast();
  const help = useDockedHelp(helpTopicOf(slot, validatorKind));
  const packageId = current?.id ?? null;
  const [saved, setSaved] = useState<string | null>(null);
  const [text, setText] = useState('');
  const [loading, setLoading] = useState(packageId !== null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [created, setCreated] = useState<CreatedStub | null>(null);
  const [methodName, setMethodName] = useState('');
  const [opened, setOpened] = useState(false);
  const areaBox = useRef<HTMLDivElement | null>(null);
  const reveal = useReveal(areaBox);

  const trusted = current ? isTrusted(current) : true;
  const lock = codeLockOf(current, 'csharp', trusted);
  const canEdit = lock === null;
  const fromUnit = info?.source.startsWith('unit:') ?? false;
  const foreign = hookName !== undefined && info !== undefined && !fromUnit;
  const shape = slot ? stubShape(slot) : null;
  const snippet = validatorSnippet(snippets, validatorKind, 'csharp');
  const stubFor = (name: string): string | null => (slot && shape ? buildStub(slot, name, shape) : snippet ? validatorStub(snippet.code, name) : null);
  const slotName = slot?.name ?? (validatorKind === 'resultValidator' ? 'resultValidator' : 'validator');
  const dirty = text !== (saved ?? '');

  useEffect(() => {
    if (!packageId) return;
    let alive = true;
    api
      .getSharedCSharp(packageId)
      .then((body) => {
        if (!alive) return;
        setSaved(body.text);
        setText(body.text ?? '');
        setError(null);
      })
      .catch((e: unknown) => alive && setError(errorMessage(e)))
      .finally(() => alive && setLoading(false));
    return () => {
      alive = false;
    };
  }, [api, packageId]);

  // Al terminar de leer la unidad: el hook enlazado si la unidad lo declara; si el slot está libre, el stub que ya hubiera de ese slot o uno
  // nuevo insertado en el texto (sin guardar), con el cursor en él. Una sola vez: lo que el usuario haga después no se pisa.
  const [target, setTarget] = useState<number | null>(null);
  useEffect(() => {
    if (loading || opened || !packageId || foreign) return;
    if (validatorKind && !snippet && !slot) return; // Los snippets aún no han llegado.
    setOpened(true);
    const unit = saved ?? '';
    if (hookName !== undefined) {
      const line = findHookLine(unit, hookName);
      if (line !== null) {
        setTarget(line);
        return;
      }
    }
    if (!slot && !validatorKind) return;
    const base = stubBaseName(baseName, slotName, 'csharp');
    const existing = findSlotStub(unit, base, firstParameterType(shape?.parameters, snippet?.code));
    if (existing) {
      setCreated({ hookName: `Hooks.${existing}`, method: existing, existing: true });
      setMethodName(existing);
      setTarget(findHookLine(unit, `Hooks.${existing}`));
      return;
    }
    const name = suggestMethodName(baseName, slotName, unit);
    const stub = stubFor(name);
    if (!stub) return;
    const inserted = insertStub(unit, stub, name);
    setText(inserted.text);
    setCreated({ hookName: inserted.hookName, method: name, existing: false });
    setMethodName(name);
    setTarget(inserted.line);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [loading, opened, packageId, foreign, snippet]);

  useLayoutEffect(() => {
    if (target === null || loading) return;
    reveal(target, undefined, false);
    setTarget(null);
  }, [target, loading, text, reveal]);

  const completion = useCSharpCompletion(null);
  const check = useCodeCheck(packageId, packageId && !foreign ? { language: 'csharp' } : null, text);
  const unitErrors = [...diagnostics, ...(remote ?? [])].filter((d, i, all) => d.file === SHARED && all.findIndex((o) => o.message === d.message && o.line === d.line) === i);
  const savedMarkers: CodeDiagnostic[] = !dirty ? unitErrors.filter((d) => d.line !== undefined).map((d) => ({ line: d.line!, column: d.column, severity: 'error' as const, message: d.message })) : [];

  // El nombre del método renombra el stub insertado (solo su declaración); uno que ya existía no se renombra desde aquí.
  const nameClash = created !== null && methodName !== created.method && isIdentifier(methodName) && new RegExp(`\\b${methodName}\\s*\\(`).test(text);
  const nameError =
    created === null || created.existing
      ? null
      : methodName === ''
        ? 'Falta el nombre.'
        : !isIdentifier(methodName)
          ? 'No es un identificador de C# válido.'
          : nameClash
            ? 'Ya hay un método con ese nombre.'
            : renameMethod(text, created.method, created.method) === null
              ? `El texto ya no declara «${created.method}»: escribe el nombre en el código o cancela.`
              : null;
  const rename = (next: string) => {
    setMethodName(next);
    if (!created || created.existing || next === created.method || !isIdentifier(next) || new RegExp(`\\b${next}\\s*\\(`).test(text)) return;
    const renamed = renameMethod(text, created.method, next);
    if (renamed === null) return;
    setText(renamed);
    setCreated({ ...created, method: next, hookName: `${created.hookName.slice(0, created.hookName.lastIndexOf('.'))}.${next}` });
  };

  const save = async (): Promise<boolean> => {
    if (!packageId) return false;
    setBusy(true);
    try {
      await persisted(() => api.saveSharedCSharp(packageId, text));
      setSaved(text === '' ? null : text);
      refresh();
      void refreshTrust();
      show('C# compartido guardado en el paquete.', 'success');
      setError(null);
      return true;
    } catch (e) {
      setError(errorMessage(e));
      return false;
    } finally {
      setBusy(false);
    }
  };

  const accept = async () => {
    if (dirty && !(await save())) return;
    if (created) onBind?.(created.hookName);
    onClose();
  };

  const showEditor = packageId !== null && !loading && !foreign;
  const preview = !packageId ? stubFor(suggestMethodName(baseName, slotName, '')) : null;
  const acceptDisabled = loading || (dirty && !canEdit) || nameError !== null;
  const acceptLabel = created ? 'Aceptar y enlazar' : dirty ? 'Guardar y cerrar' : 'Cerrar';

  return (
    <EditDialog
      title={titleOf(props, 'csharp')}
      className="hook-dialog"
      onCancel={onClose}
      onAccept={() => void accept()}
      acceptDisabled={acceptDisabled}
      acceptBusy={busy}
      acceptLabel={acceptLabel}
      footerStart={
        <>
          {help.button}
          {showEditor && dirty && (
            <Button onClick={() => void save()} busy={busy} disabled={!canEdit} title={canEdit ? undefined : 'El paquete está bloqueado: mira el aviso de arriba.'}>
              Guardar C#
            </Button>
          )}
        </>
      }
    >
      <Layout
        help={help}
        top={
          <>
            <CodeLockNotice lock={lock} where={<code>{SHARED}</code>} onTrust={() => void ensureTrusted()} />
            <Hint slot={slot} validatorKind={validatorKind} language="csharp" />
            {error && (
              <p className="inspector-warning" role="alert">
                {error}
              </p>
            )}
          </>
        }
      >
        {loading && <p className="muted">Leyendo {SHARED}…</p>}

        {!loading && foreign && info && <ForeignInfo name={info.name} facts={[['Firma', <code key="s">{info.signature}</code>], ['Origen', <code key="o">{info.source}</code>], ...(info.description ? ([['Descripción', info.description]] as [string, ReactNode][]) : [])]} where="la unidad C# del paquete" />}

        {preview && (
          <CodeEditor className="hook-code__preview" aria-label="Vista previa del stub" language="csharp" readOnly rows={Math.min(14, Math.max(4, preview.split('\n').length))} value={previewStub('', preview)} />
        )}

        {showEditor && (
          <>
            {hookName !== undefined && created && !created.existing && (
              <p className="pgrid-dialog__hint" role="note">
                «{hookName}» no está en la unidad: se ha añadido un método nuevo que se enlaza en su lugar al aceptar.
              </p>
            )}
            {mixed && created && (
              <p className="pgrid-dialog__hint inspector-warning" role="note">
                Los steps seleccionados tienen hooks distintos en este slot; el que se enlace aquí se escribe en todos al aceptar.
              </p>
            )}
            {(slot || validatorKind) && !created && hookName === undefined && opened && !stubFor('X') && (
              <p className="inspector-warning" role="note">
                No se puede generar un stub: la firma no se reconoce. Escríbelo a mano en el C# del paquete.
              </p>
            )}
            {created && !created.existing && slot?.unitCompatible === false && (
              <p className="inspector-warning" role="note">
                Algún tipo de esta firma no lo referencia la unidad C# del paquete: el stub puede no compilar y el hook no llegaría a registrarse.
              </p>
            )}
            {created?.existing && (
              <p className="pgrid-dialog__hint" role="note">
                La unidad ya tiene un método para este {slot ? 'slot' : 'validador'}: <code>{created.hookName}</code>. Se abre ese y se enlaza al aceptar.
              </p>
            )}
            {created && !created.existing && (
              <>
                <label className="hook-code__name">
                  <span>
                    Nombre del método (clase <code>{created.hookName.slice(0, created.hookName.lastIndexOf('.'))}</code>)
                  </span>
                  <input type="text" value={methodName} disabled={!canEdit} aria-invalid={nameError ? true : undefined} onChange={(e) => rename(e.target.value)} />
                </label>
                {nameError && (
                  <p className="ui-field__error" role="alert">
                    {nameError}
                  </p>
                )}
              </>
            )}
            <div ref={areaBox} className="hook-code__editor">
              <CodeEditor
                aria-label="C# compartido (csharp/shared.cs)"
                language="csharp"
                rows={EDITOR_ROWS}
                value={text}
                disabled={!canEdit}
                onChange={setText}
                completions={[completion]}
                diagnostics={editorMarkers(check.markers, savedMarkers, check.state.status === 'done' && !check.stale)}
              />
              {dirty && canEdit && <p className="muted">Cambios sin guardar{created && !created.existing ? ' (el stub está insertado, aún no guardado)' : ''}.</p>}
            </div>
            <CodeCheckPanel check={check} onReveal={(line, column) => reveal(line, column)} />
            {check.state.status === 'idle' && unitErrors.length > 0 && (
              <ul className="inspector-errors csharp-diagnostics" aria-label="Errores del C# compartido">
                {unitErrors.map((d, i) => (
                  <li key={`${i}-${d.message}`} role="alert">
                    {d.line !== undefined ? `Línea ${d.line}${d.column !== undefined ? `, columna ${d.column}` : ''}: ` : ''}
                    {d.message}
                  </li>
                ))}
              </ul>
            )}
          </>
        )}
      </Layout>
    </EditDialog>
  );
}

/** Un hook o validador que no se edita aquí (de otro origen): sus datos en solo lectura. */
function ForeignInfo({ name, facts, where }: { name: string; facts: [string, ReactNode][]; where: string }) {
  return (
    <div className="hook-code__foreign">
      <p>
        <code>{name}</code> no es de {where}: se muestra su origen, y no se edita aquí.
      </p>
      <dl className="hook-code__facts">
        {facts.map(([term, value]) => (
          <div key={term} className="hook-code__fact">
            <dt>{term}</dt>
            <dd>{value}</dd>
          </div>
        ))}
      </dl>
    </div>
  );
}

// ── JavaScript ──────────────────────────────────────────────────────────────────────────────────────────────────────────

/** Los schemas JSON de `args.result` y `args.input` (los del step), leídos del paquete para completar sus campos. */
function useArgsSchemas(names: HookCodeDialogProps['schemas']): { result?: SchemaNode | null; input?: SchemaNode | null } {
  const api = useApi();
  const { current } = usePackages();
  const packageId = current?.id ?? null;
  const [schemas, setSchemas] = useState<{ result?: SchemaNode | null; input?: SchemaNode | null }>({});
  const output = names?.output;
  const input = names?.input;
  useEffect(() => {
    if (!packageId || (!output && !input)) return;
    let alive = true;
    const read = (name: string | undefined) =>
      name ? api.getSchema(packageId, name).then((v: JsonValue) => (v && typeof v === 'object' && !Array.isArray(v) ? (v as SchemaNode) : null), () => null) : Promise.resolve(null);
    void Promise.all([read(output), read(input)]).then(([result, inputSchema]) => alive && setSchemas({ result, input: inputSchema }));
    return () => {
      alive = false;
    };
  }, [api, packageId, output, input]);
  return schemas;
}

interface CreatedFunction {
  library: string;
  fn: string;
  existing: boolean;
  /** El texto justo tras insertar (mientras no cambie, se puede llevar a otra librería). */
  inserted: string;
}

function JsCodeDialog(props: HookCodeDialogProps) {
  const { slot, validatorKind, hookName, mixed = false, baseName, onBind, onClose } = props;
  const api = useApi();
  const { current, persisted, refreshTrust } = usePackages();
  const scripts = useScripts();
  const hooks = useHooks();
  const { remote } = useValidation();
  const snippets = useCodeSnippets();
  const { show } = useToast();
  const help = useDockedHelp(helpTopicOf(slot, validatorKind));
  const argsSchemas = useArgsSchemas(props.schemas);
  const packageId = current?.id ?? null;
  const lock = codeLockOf(current, 'javascript', true);
  const canEdit = lock === null;
  const validator = validatorKind !== undefined;
  const snippet = validatorSnippet(snippets, validatorKind, 'javascript');
  const unsupported = slot && !(slot.languages ?? ['csharp']).includes('javascript') ? (slot.jsUnsupported ?? 'Este slot solo admite C#.') : null;
  const header = slot ? slot.jsHeader : snippet?.header;
  const slotName = slot?.name ?? (validatorKind === 'resultValidator' ? 'resultValidator' : 'validator');

  const bound = hookName ? parseJsName(hookName) : null;
  const ownLibrary = bound !== null && scripts.libraries.some((l) => l.name === bound.library);
  const boundFunction = hookName ? hooks.scriptFunctions.find((f) => f.name === hookName) : undefined;
  const foreign = bound !== null && !ownLibrary && boundFunction !== undefined;

  const [library, setLibrary] = useState<string | null>(null);
  const [choice, setChoice] = useState<string>(NEW_LIBRARY);
  const [newLibrary, setNewLibrary] = useState('hooks');
  const [fnName, setFnName] = useState('');
  const [created, setCreated] = useState<CreatedFunction | null>(null);
  const [text, setText] = useState('');
  const [saved, setSaved] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [opened, setOpened] = useState(false);
  const areaBox = useRef<HTMLDivElement | null>(null);
  const reveal = useReveal(areaBox);
  const [target, setTarget] = useState<number | null>(null);

  const libraryText = useCallback((name: string) => scripts.libraries.find((l) => l.name === name)?.text ?? '', [scripts.libraries]);

  /** Inserta la función `fn` en la librería `name` (existente o nueva) como texto de trabajo. */
  const insertInto = useCallback(
    (name: string, fn: string) => {
      const base = libraryText(name);
      const inserted = insertJsFunction(base, buildJsStub(header, fn, validator), fn);
      setLibrary(name);
      setSaved(scripts.libraries.some((l) => l.name === name) ? base : null);
      setText(inserted.text);
      setCreated({ library: name, fn, existing: false, inserted: inserted.text });
      setTarget(inserted.line);
    },
    [libraryText, header, validator, scripts.libraries],
  );

  // Al tener las librerías: la del hook enlazado, posicionada en su función; si el slot está libre, la función que ya hubiera de ese slot o una
  // nueva añadida a la primera librería del paquete (o a una nueva, `hooks`), sin guardar. Una sola vez.
  useEffect(() => {
    if (opened || scripts.loading || !packageId || unsupported || foreign) return;
    if (validator && !snippet) return; // Los snippets aún no han llegado.
    setOpened(true);
    if (bound && ownLibrary) {
      const existing = libraryText(bound.library);
      setLibrary(bound.library);
      setText(existing);
      setSaved(existing);
      setTarget(findJsFunctionLine(existing, bound.fn));
      return;
    }
    const found = findJsSlotStub(scripts.libraries, stubBaseName(baseName, slotName, 'javascript'));
    if (found) {
      const existing = libraryText(found.library);
      setLibrary(found.library);
      setText(existing);
      setSaved(existing);
      setCreated({ library: found.library, fn: found.fn, existing: true, inserted: existing });
      setFnName(found.fn);
      setChoice(found.library);
      setTarget(findJsFunctionLine(existing, found.fn));
      return;
    }
    const first = scripts.libraries[0]?.name;
    const target = first ?? 'hooks';
    setChoice(first ?? NEW_LIBRARY);
    const fn = suggestJsFunctionName(baseName, slotName, libraryText(target));
    setFnName(fn);
    insertInto(target, fn);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [opened, scripts.loading, packageId, unsupported, foreign, snippet]);

  useLayoutEffect(() => {
    if (target === null || library === null) return;
    reveal(target, undefined, false);
    setTarget(null);
  }, [target, library, text, reveal]);

  const dirty = library !== null && text !== (saved ?? '');
  const pristine = created !== null && !created.existing && text === created.inserted;
  const chosenLibrary = choice === NEW_LIBRARY ? newLibrary.trim() : choice;
  const libraryError =
    !created || created.existing || choice !== NEW_LIBRARY
      ? null
      : chosenLibrary === ''
        ? 'Falta el nombre de la librería.'
        : !isLibraryName(chosenLibrary)
          ? 'Solo letras, números, «.», «-» y «_».'
          : scripts.libraries.some((l) => l.name === chosenLibrary)
            ? 'Ya existe una librería con ese nombre: elígela en la lista.'
            : null;
  const fnClash = created !== null && fnName !== created.fn && isJsIdentifier(fnName) && exportsFunction(text, fnName);
  const fnError =
    !created || created.existing
      ? null
      : fnName === ''
        ? 'Falta el nombre.'
        : !isJsIdentifier(fnName)
          ? 'No es un identificador de JavaScript válido.'
          : fnClash
            ? 'La librería ya exporta una función con ese nombre.'
            : renameJsFunction(text, created.fn, created.fn) === null
              ? `La librería ya no exporta «${created.fn}»: escribe el nombre en el código o cancela.`
              : null;

  const renameFn = (next: string) => {
    setFnName(next);
    if (!created || created.existing || next === created.fn || !isJsIdentifier(next) || exportsFunction(text, next)) return;
    const renamed = renameJsFunction(text, created.fn, next);
    if (renamed === null) return;
    const wasPristine = text === created.inserted;
    setText(renamed);
    setCreated({ ...created, fn: next, inserted: wasPristine ? renamed : created.inserted });
  };

  // Cambiar de librería lleva la función nueva a la otra mientras el texto sea el recién insertado (si ya se escribió, se guarda o se cancela).
  const moveTo = (nextChoice: string, nextNew = newLibrary) => {
    setChoice(nextChoice);
    if (!created || created.existing || !pristine) return;
    const name = nextChoice === NEW_LIBRARY ? nextNew.trim() : nextChoice;
    if (name === '' || !isLibraryName(name) || (nextChoice === NEW_LIBRARY && scripts.libraries.some((l) => l.name === name))) return;
    insertInto(name, created.fn);
  };

  const completions = useMemo(
    () => [
      scriptCompletionSource({
        library: true,
        libraries: scripts.libraries.map((l) => l.name).filter((n) => n !== library),
        hostFunctions: scripts.hostFunctions,
        hookMembers: slot?.jsMembers,
        validatorMembers: snippet?.members,
        argsSchemas,
      }),
    ],
    [scripts.libraries, scripts.hostFunctions, library, slot?.jsMembers, snippet?.members, argsSchemas],
  );

  const file = library !== null ? `scripts/${library}.js` : null;
  const libraryErrors = (remote ?? []).filter((d) => file !== null && d.file === file);
  const savedMarkers: CodeDiagnostic[] = !dirty ? libraryErrors.filter((d) => d.line !== undefined).map((d) => ({ line: d.line!, column: d.column, severity: 'error' as const, message: d.message })) : [];
  const checkedFunction = created?.fn ?? bound?.fn;
  const check = useCodeCheck(packageId, library !== null ? { language: 'javascript', library, ...(checkedFunction ? { function: checkedFunction } : {}) } : null, text);

  const save = async (): Promise<boolean> => {
    if (!packageId || library === null) return false;
    setBusy(true);
    try {
      await persisted(() => api.savePackageScript(packageId, library, text));
      setSaved(text);
      scripts.refresh();
      hooks.refresh();
      void refreshTrust();
      show(`Librería «${library}» guardada en el paquete.`, 'success');
      setError(null);
      return true;
    } catch (e) {
      setError(errorMessage(e));
      return false;
    } finally {
      setBusy(false);
    }
  };

  const accept = async () => {
    if (dirty && !(await save())) return;
    if (created) onBind?.(`js:${created.library}.${created.fn}`);
    onClose();
  };

  const showEditor = library !== null;
  const acceptDisabled = (dirty && !canEdit) || libraryError !== null || fnError !== null;
  const acceptLabel = created ? 'Aceptar y enlazar' : dirty ? 'Guardar y cerrar' : 'Cerrar';
  const preview = !packageId && !unsupported ? buildJsStub(header, suggestJsFunctionName(baseName, slotName, ''), validator) : null;

  return (
    <EditDialog
      title={titleOf(props, 'javascript')}
      className="hook-dialog"
      onCancel={onClose}
      onAccept={() => void accept()}
      acceptDisabled={acceptDisabled}
      acceptBusy={busy}
      acceptLabel={acceptLabel}
      footerStart={
        <>
          {help.button}
          {showEditor && dirty && (
            <Button onClick={() => void save()} busy={busy} disabled={!canEdit} title={canEdit ? undefined : 'El paquete está bloqueado: mira el aviso de arriba.'}>
              Guardar JavaScript
            </Button>
          )}
        </>
      }
    >
      <Layout
        help={help}
        top={
          <>
            <CodeLockNotice lock={lock} where={<code>scripts/&lt;librería&gt;.js</code>} />
            <Hint slot={slot} validatorKind={validatorKind} language="javascript" />
            {error && (
              <p className="inspector-warning" role="alert">
                {error}
              </p>
            )}
            {unsupported && (
              <p className="inspector-warning" role="note">
                Este slot solo admite C#: {unsupported}
              </p>
            )}
          </>
        }
      >
        {foreign && boundFunction && (
          <ForeignInfo
            name={hookName!}
            facts={[
              ['Librería', <code key="l">{boundFunction.library}</code>],
              ['Origen', <code key="o">{boundFunction.source}</code>],
            ]}
            where="una librería del paquete"
          />
        )}

        {preview && <CodeEditor className="hook-code__preview" aria-label="Vista previa del stub" language="javascript" readOnly rows={Math.min(14, Math.max(4, preview.split('\n').length))} value={preview} />}

        {packageId && scripts.loading && !opened && <p className="muted">Leyendo las librerías del paquete…</p>}

        {showEditor && (
          <>
            {hookName !== undefined && created && !created.existing && (
              <p className="pgrid-dialog__hint" role="note">
                «{hookName}» no está en ninguna librería: se ha añadido una función nueva que se enlaza en su lugar al aceptar.
              </p>
            )}
            {mixed && created && (
              <p className="pgrid-dialog__hint inspector-warning" role="note">
                Los steps seleccionados tienen hooks distintos en este slot; el que se enlace aquí se escribe en todos al aceptar.
              </p>
            )}
            {created?.existing && (
              <p className="pgrid-dialog__hint" role="note">
                La librería <code>{created.library}</code> ya exporta una función para este {slot ? 'slot' : 'validador'}: <code>{`js:${created.library}.${created.fn}`}</code>. Se
                abre esa y se enlaza al aceptar.
              </p>
            )}
            {created && !created.existing && (
              <div className="hook-code__fields">
                <label className="hook-code__name">
                  <span>Librería</span>
                  <select value={choice} disabled={!canEdit || !pristine} title={pristine ? undefined : 'Ya has cambiado el código: guarda o cancela para usar otra librería.'} onChange={(e) => moveTo(e.target.value)}>
                    {scripts.libraries.map((l) => (
                      <option key={l.name} value={l.name}>
                        {l.name}
                      </option>
                    ))}
                    <option value={NEW_LIBRARY}>(nueva librería)</option>
                  </select>
                </label>
                {choice === NEW_LIBRARY && (
                  <label className="hook-code__name">
                    <span>Nombre de la nueva librería</span>
                    <input
                      type="text"
                      value={newLibrary}
                      disabled={!canEdit || !pristine}
                      aria-invalid={libraryError ? true : undefined}
                      onChange={(e) => {
                        setNewLibrary(e.target.value);
                        moveTo(NEW_LIBRARY, e.target.value);
                      }}
                    />
                  </label>
                )}
                <label className="hook-code__name">
                  <span>Nombre de la función</span>
                  <input type="text" value={fnName} disabled={!canEdit} aria-invalid={fnError ? true : undefined} onChange={(e) => renameFn(e.target.value)} />
                </label>
              </div>
            )}
            {libraryError && (
              <p className="ui-field__error" role="alert">
                {libraryError}
              </p>
            )}
            {fnError && (
              <p className="ui-field__error" role="alert">
                {fnError}
              </p>
            )}
            <div ref={areaBox} className="hook-code__editor">
              <CodeEditor
                aria-label={`Librería JavaScript (scripts/${library}.js)`}
                language="javascript"
                rows={EDITOR_ROWS}
                value={text}
                disabled={!canEdit}
                onChange={setText}
                completions={completions}
                diagnostics={editorMarkers(check.markers, savedMarkers, check.state.status === 'done' && !check.stale)}
              />
              {dirty && canEdit && <p className="muted">Cambios sin guardar{created && !created.existing ? ' (la función está añadida, aún no guardada)' : ''}.</p>}
            </div>
            <CodeCheckPanel check={check} onReveal={(line, column) => reveal(line, column)} />
          </>
        )}
      </Layout>
    </EditDialog>
  );
}
