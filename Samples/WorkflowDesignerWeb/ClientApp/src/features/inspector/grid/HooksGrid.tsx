// Pestaña «Hooks» (§14): dos columnas, nombre | valor, una línea por fila. Una fila por slot de `hooks:` con un selector de lenguaje
// (C# | JS) y un desplegable de lo que encaja en el slot en ese lenguaje (los hooks registrados con una de sus firmas, o las funciones
// JavaScript `js:<librería>.<función>`), y dos filas, `validators` y `resultValidators`, con un resumen («2 validadores») y un botón «…»
// que abre un diálogo con la lista ordenable, su propio selector de lenguaje y «Crear stub». En la fila de un slot, «…» y el doble clic
// abren el diálogo de código (`codeDialog`, ver ../HookCodeDialog.tsx) en el lenguaje elegido para editar el hook enlazado o crear un stub.
// El lenguaje no se guarda aparte: lo dice el nombre (`js:…` es JavaScript), y un slot sin nada empieza en C#. Mismas convenciones que
// PropertyGrid (divisor, filtro, descripción de la fila enfocada, negrita si hay valor, «Quitar», Enter/F2/Esc/↑↓) y edición de varios
// steps a la vez.
//
// Props
//   slots                HookSlotDto[]    Slots a mostrar (los de `hookSlots` del tipo; con varios steps, los comunes: `commonSlots`).
//   registered           HookInfoDto[]    Lo que registra el servidor (`useHooks().hooks`).
//   schemas              string[]         Schemas del paquete: se ofrecen como `schema:<Nombre>` en resultValidators.
//   scriptFunctions      ScriptFunctionDto[]  Funciones JS que valen como validador (`useHooks().scriptFunctions`): se ofrecen por su
//                        nombre `js:<librería>.<función>` en validators y en resultValidators.
//   values               HooksGridValue[] `{ hooks, validators, resultValidators }` de cada step editado (el elemento i es el step i).
//   onChange             (changes: HooksGridChange[]) => void  Un parche por step que cambia (`{ index, patch }`); el parche usa el mismo
//                        formato de `StepPatch`: un campo null = quitarlo (un `hooks` sin slots también es null).
//   codeDialog           ComponentType<HookCodeDialogProps>  Diálogo de código de un hook (si falta, no hay «…» de código en los slots).
//   baseName             string           Base del nombre sugerido de un stub nuevo (`<baseName>_<Slot>`; el id del step).
//   stepSchemas          { output?, input? }  Schemas del step (`outputSchema`/`inputSchema`): el diálogo JS completa con ellos `args.result`/`args.input`.
//   showValidators / showResultValidators  Si el tipo admite esas listas (por defecto true; con varios steps, que lo admitan todos).
//   label, defaultSplit, onSplitChange, className  Como en PropertyGrid (label por defecto «Hooks»).
//
// Compatibilidad de firma: un hook se ofrece en un slot si `HookInfoDto.signature` es igual, como texto, a una de las firmas que el motor
// enlaza al slot (`HookSlotDto.signatures`: la sin `next` y, en un slot «alrededor», la antigua con `next`; `slotAccepts`). El servidor las
// emite con la misma función sobre el tipo de delegado, así que la igualdad de texto es igualdad de tipo. Lo que el servidor acepta con
// variancia de delegados no se puede decidir sin los tipos y no se ofrece. Los validadores no se filtran por firma: su tipo de delegado es
// único por clase (`stepValidator`, `resultValidator`). Un slot solo C# (`languages` sin `javascript`) no ofrece funciones JavaScript.
// Un valor guardado que el servidor ya no tiene se muestra «(no registrado)» y uno registrado pero con otra firma «(firma incompatible)»;
// ambos se conservan hasta que se cambien o quiten. Con varios steps, una celda con valores distintos muestra «(varios valores)» y
// solo al activarla se edita (la lista parte vacía) y se escribe en todos.
// Las dos listas ofrecen además las funciones JavaScript (`js:<librería>.<función>`, §18.7) en un grupo «JavaScript»; un `js:` que el
// servidor no lista se muestra «(no encontrada)» y también se conserva.
import { useId, useMemo, useRef, useState, type ComponentType, type CSSProperties, type KeyboardEvent } from 'react';
import type { HookInfoDto, HookKind, HookSlotDto, JsonValue, ScriptFunctionDto } from '../../../api/types';
import { aggregateValues, changesFor, editorValue, revertChanges, sameSignature } from '../../../domain/commonFields';
import { languageOfName, slotAccepts, type HookLanguage } from '../../../domain/hookStub';
import { Button } from '../../../shared/ui';
import { EditDialog } from './EditDialog';
import { DescriptionBar, EllipsisButton, FilterBox, MixedCell, RemoveSlot, Splitter, SummaryText, firstControl, matcher, rowOf, useRowFocus, useSplit } from './gridParts';

/** Hooks de un step: lo mismo que `StepNodeDto.hooks/validators/resultValidators`. */
export interface HooksGridValue {
  hooks?: Record<string, string>;
  validators?: string[];
  resultValidators?: string[];
}

/** Parche de un step; null quita el campo (formato de `StepPatch`). */
export interface HooksGridPatch {
  hooks?: Record<string, string> | null;
  validators?: string[] | null;
  resultValidators?: string[] | null;
}

export interface HooksGridChange {
  index: number;
  patch: HooksGridPatch;
}

/** Lo que recibe el diálogo de código de un hook: el slot (o el nombre de un validador de una lista) y qué hacer al enlazar un hook nuevo. */
export interface HookCodeDialogProps {
  /** Slot de `hooks:` que se edita; ausente al abrir el código de un validador de una lista. */
  slot?: HookSlotDto;
  /** Tipo del validador de una lista (`validators` → `stepValidator`, `resultValidators` → `resultValidator`); ausente en un slot. */
  validatorKind?: 'stepValidator' | 'resultValidator';
  /** Lenguaje elegido en la fila; ausente = el del nombre enlazado (`js:…` es JavaScript) o C#. */
  language?: HookLanguage;
  /** Schemas del step, para completar `args.result` y `args.input` en JavaScript. */
  schemas?: { output?: string; input?: string };
  /** Hook enlazado (nombre registrado); ausente = slot libre (se ofrece un stub). */
  hookName?: string;
  /** Lo que el servidor sabe de ese hook (firma, origen), si está registrado. */
  info?: HookInfoDto;
  /** Con varios steps y valores distintos en el slot, no hay un hook único. */
  mixed?: boolean;
  /** Base del nombre sugerido para el stub. */
  baseName: string;
  /** Enlaza el hook (nombre registrado) al slot al aceptar. */
  onBind?: (hookName: string) => void;
  onClose: () => void;
}

export interface HooksGridProps {
  slots: HookSlotDto[];
  registered: HookInfoDto[];
  schemas?: string[];
  scriptFunctions?: ScriptFunctionDto[];
  values: HooksGridValue[];
  onChange: (changes: HooksGridChange[]) => void;
  showValidators?: boolean;
  showResultValidators?: boolean;
  codeDialog?: ComponentType<HookCodeDialogProps>;
  baseName?: string;
  stepSchemas?: { output?: string; input?: string };
  label?: string;
  defaultSplit?: number;
  onSplitChange?: (percent: number) => void;
  className?: string;
}

const SCHEMA_PREFIX = 'schema:';
const JS_PREFIX = 'js:';
type ListName = 'validators' | 'resultValidators';

const LIST_HINTS: Record<ListName, string> = {
  validators: 'Validación semántica del resultado, en orden; el primero que falla repite el step. «js:librería.función» usa una función de una librería JS.',
  resultValidators: 'Contrato de la respuesta, en orden. «schema:Nombre» la valida contra un schema del paquete; «js:librería.función», con una función de una librería JS.',
};

/** Origen de una función JS para la etiqueta de la opción: `(paquete)`, `(host)` o `(plugin:<id>)`. */
const jsSource = (source: string) => (source === 'package' ? 'paquete' : source);

/** Las funciones JS como opciones del grupo «JavaScript» (el valor es el nombre `js:…`; `source` dice si es del paquete). */
const jsOptions = (functions: readonly ScriptFunctionDto[]): ListOption[] =>
  functions.map((f) => ({ value: f.name, label: `${f.name} (${jsSource(f.source)})`, group: 'js' as const, source: f.source }));

const slotKey = (name: string) => `slot:${name}`;
const listKey = (name: ListName) => `list:${name}`;

/** Valor de una clave de fila en un step: el hook de un slot, o la lista (vacía = ausente). */
function read(value: HooksGridValue, key: string): JsonValue | undefined {
  if (key.startsWith('slot:')) return value.hooks?.[key.slice(5)];
  const list = value[key.slice(5) as ListName];
  return list && list.length > 0 ? list : undefined;
}

/** Parche que deja `next` en una clave de fila de un step. */
function patchFor(value: HooksGridValue, key: string, next: JsonValue | undefined): HooksGridPatch {
  if (key.startsWith('slot:')) {
    const hooks = { ...(value.hooks ?? {}) };
    if (next === undefined) delete hooks[key.slice(5)];
    else hooks[key.slice(5)] = next as string;
    return { hooks: Object.keys(hooks).length > 0 ? hooks : null };
  }
  return { [key.slice(5)]: Array.isArray(next) && next.length > 0 ? next : null } as HooksGridPatch;
}

function toChanges(values: HooksGridValue[], key: string, changes: { index: number; value: JsonValue | undefined }[]): HooksGridChange[] {
  return changes.map((c) => ({ index: c.index, patch: patchFor(values[c.index]!, key, c.value) }));
}

export function HooksGrid({
  slots,
  registered,
  schemas = [],
  scriptFunctions = [],
  values,
  onChange,
  showValidators = true,
  showResultValidators = true,
  codeDialog,
  baseName = 'Step',
  stepSchemas,
  label = 'Hooks',
  defaultSplit = 38,
  onSplitChange,
  className,
}: HooksGridProps) {
  const baseId = useId();
  const bodyRef = useRef<HTMLDivElement | null>(null);
  const [split, setSplit] = useSplit(defaultSplit, onSplitChange);
  const [filter, setFilter] = useState('');
  const { active, rootRef, handleNavigation, onFocus: trackFocus, focusRow } = useRowFocus();

  const latest = useRef({ values, onChange });
  latest.current = { values, onChange };
  const snapshot = useRef<{ key: string; values: (JsonValue | undefined)[] } | null>(null);
  const readAll = (key: string) => latest.current.values.map((v) => read(v, key));

  const match = useMemo(() => matcher(filter), [filter]);
  const filtering = filter.trim() !== '';
  const lists = useMemo(
    () => ([showValidators ? 'validators' : null, showResultValidators ? 'resultValidators' : null] as (ListName | null)[]).filter((n): n is ListName => n !== null && match(n)),
    [showValidators, showResultValidators, match],
  );
  const visibleSlots = useMemo(() => slots.filter((s) => match(s.name)), [slots, match]);
  const rowKeys = [...lists.map(listKey), ...visibleSlots.map((s) => slotKey(s.name))];
  const tabKey = active !== null && rowKeys.includes(active) ? active : rowKeys[0];
  const hooksOnly = useMemo(() => registered.filter((h) => h.kind === 'hook'), [registered]);
  const ofKind = (kind: HookKind) => registered.filter((h) => h.kind === kind);
  const activeSlot = active?.startsWith('slot:') ? slots.find((s) => slotKey(s.name) === active) : undefined;
  const activeList = active?.startsWith('list:') ? (active.slice(5) as ListName) : undefined;

  const emit = (key: string, next: JsonValue | undefined) => {
    const { values: current, onChange: notify } = latest.current;
    const changes = toChanges(current, key, changesFor(current.map((v) => read(v, key)), next));
    if (changes.length > 0) notify(changes);
  };

  const onFocusIn = (e: React.FocusEvent<HTMLElement>) => {
    trackFocus(e);
    const key = rowOf(e.target)?.dataset.rowKey;
    if (key && snapshot.current?.key !== key) snapshot.current = { key, values: readAll(key) };
  };
  const onFocusOut = (e: React.FocusEvent<HTMLElement>) => {
    const row = rowOf(e.target);
    if (row && !row.contains(e.relatedTarget as Node | null)) snapshot.current = null;
  };
  const revert = (row: HTMLElement): boolean => {
    const s = snapshot.current;
    if (!s) return false;
    const { values: current, onChange: notify } = latest.current;
    const changes = toChanges(current, s.key, revertChanges(readAll(s.key), s.values));
    if (changes.length > 0) notify(changes);
    focusRow(row);
    return true;
  };

  const onKeyDown = (e: KeyboardEvent<HTMLDivElement>) => {
    if (e.defaultPrevented || handleNavigation(e)) return;
    const row = rowOf(e.target);
    if (!row) return;
    const target = e.target as HTMLElement;
    const key = row.dataset.rowKey ?? '';
    if (e.key === 'Enter' || (e.key === 'F2' && target === row)) {
      if (target === row) {
        e.preventDefault();
        const control = firstControl(row);
        if (control?.classList.contains('pgrid__mixed') || (control?.classList.contains('pgrid__ellipsis') && key.startsWith('list:'))) control.click();
        else control?.focus();
      } else if (target instanceof HTMLSelectElement || target instanceof HTMLInputElement) {
        e.preventDefault();
        if (snapshot.current) snapshot.current = { ...snapshot.current, values: readAll(snapshot.current.key) };
        focusRow(row);
      }
    } else if (e.key === 'Escape') {
      const reverted = revert(row);
      if (target !== row) {
        e.stopPropagation();
        if (!reverted) focusRow(row);
      }
    }
  };

  const style = { '--pgrid-split': `${split}%` } as CSSProperties;
  const descId = `${baseId}-desc`;
  const empty = values.length === 0 || rowKeys.length === 0;

  return (
    <div className={['pgrid', 'pgrid--hooks', className].filter(Boolean).join(' ')} style={style}>
      <div
        className="pgrid__toolbar"
        onKeyDown={(e) => {
          if (e.key === 'ArrowDown') {
            e.preventDefault();
            focusRow(rootRef.current?.querySelector<HTMLElement>('[data-row-key]') ?? undefined);
          }
        }}
      >
        <FilterBox value={filter} onChange={setFilter} label="Filtrar hooks" />
      </div>
      <div className="pgrid__body" ref={bodyRef}>
        <div role="treegrid" aria-label={label} aria-describedby={descId} className="pgrid__grid" ref={rootRef} onKeyDown={onKeyDown} onFocus={onFocusIn} onBlur={onFocusOut}>
          {empty ? (
            <p className="pgrid__empty muted">{filtering ? 'Nada coincide con el filtro.' : 'Este step no tiene hooks.'}</p>
          ) : (
            <>
              {lists.map((name) => (
                <ListRow
                  key={name}
                  name={name}
                  controlId={`${baseId}-${name}`}
                  values={values.map((v) => read(v, listKey(name)) as string[] | undefined)}
                  codeDialog={codeDialog}
                  baseName={baseName}
                  stepSchemas={stepSchemas}
                  tabIndex={tabKey === listKey(name) ? 0 : -1}
                  options={
                    name === 'validators'
                      ? [...ofKind('stepValidator').map((h) => ({ value: h.name, label: h.name, signature: h.signature, source: h.source, info: h })), ...jsOptions(scriptFunctions)]
                      : [
                          ...ofKind('resultValidator').map((h) => ({ value: h.name, label: h.name, signature: h.signature, source: h.source, info: h })),
                          ...schemas.map((s) => ({ value: `${SCHEMA_PREFIX}${s}`, label: `${SCHEMA_PREFIX}${s}` })),
                          ...jsOptions(scriptFunctions),
                        ]
                  }
                  onChange={(next) => emit(listKey(name), next)}
                />
              ))}
              {visibleSlots.map((slot) => (
                <SlotRow
                  key={slot.name}
                  slot={slot}
                  controlId={`${baseId}-s-${slots.indexOf(slot)}`}
                  values={values.map((v) => v.hooks?.[slot.name])}
                  registered={registered}
                  hooks={hooksOnly}
                  scriptFunctions={scriptFunctions}
                  codeDialog={codeDialog}
                  baseName={baseName}
                  stepSchemas={stepSchemas}
                  tabIndex={tabKey === slotKey(slot.name) ? 0 : -1}
                  onChange={(next) => emit(slotKey(slot.name), next)}
                />
              ))}
            </>
          )}
        </div>
        {!empty && <Splitter split={split} onSplit={setSplit} container={bodyRef} />}
      </div>
      <DescriptionBar id={descId} title={activeSlot?.name ?? activeList}>
        {activeSlot && <SlotDescription slot={activeSlot} hooks={hooksOnly} count={values.length} />}
        {activeList && (
          <>
            <span className="pgrid__desc-part">{LIST_HINTS[activeList]}</span>
            {values.length > 1 && <span className="pgrid__desc-part">{`Se escribe en los ${values.length} elementos seleccionados.`}</span>}
          </>
        )}
      </DescriptionBar>
    </div>
  );
}

function SlotDescription({ slot, hooks, count }: { slot: HookSlotDto; hooks: HookInfoDto[]; count: number }) {
  const fit = hooks.filter((h) => slotAccepts(slot, h.signature, sameSignature)).length;
  const js = (slot.languages ?? ['csharp']).includes('javascript');
  return (
    <>
      {slot.description && <span className="pgrid__desc-part">{slot.description}</span>}
      <span className="pgrid__desc-part pgrid__desc-mono">{slot.signature}</span>
      <span className="pgrid__desc-part">{`Hooks con esa firma: ${fit} de ${hooks.length} registrados.`}</span>
      <span className="pgrid__desc-part">{js ? 'Admite C# y JavaScript.' : `Solo C#${slot.jsUnsupported ? `: ${slot.jsUnsupported}` : '.'}`}</span>
      {count > 1 && <span className="pgrid__desc-part">{`Se escribe en los ${count} elementos seleccionados.`}</span>}
    </>
  );
}

/** Hace falta el mismo cuidado de foco que en PropertyGrid al sustituir el botón «varios valores» por su editor. */
function useActivation(rowRef: React.RefObject<HTMLElement | null>, selector: string) {
  const [activated, setActivated] = useState(false);
  const activating = useRef(false);
  const activate = () => {
    activating.current = true;
    setActivated(true);
    requestAnimationFrame(() => {
      rowRef.current?.querySelector<HTMLElement>(selector)?.focus();
      activating.current = false;
    });
  };
  const onBlur = (e: React.FocusEvent<HTMLElement>) => {
    if (!activating.current && !e.currentTarget.contains(e.relatedTarget as Node | null)) setActivated(false);
  };
  return { activated, activate, onBlur, reset: () => setActivated(false) };
}

interface SlotRowProps {
  slot: HookSlotDto;
  controlId: string;
  values: (string | undefined)[];
  registered: HookInfoDto[];
  hooks: HookInfoDto[];
  scriptFunctions: readonly ScriptFunctionDto[];
  codeDialog: ComponentType<HookCodeDialogProps> | undefined;
  baseName: string;
  stepSchemas?: { output?: string; input?: string };
  tabIndex: number;
  onChange: (next: string | undefined) => void;
}

/**
 * Selector C# | JS de una fila: un grupo de radios compacto; JavaScript apagado si no se admite, con «solo C#» escrito al lado (el motivo entero en su
 * título, en el del botón JS y en la barra de descripción: la fila no tiene sitio para él sin aplastar el desplegable).
 */
function LanguageSwitch({ label, value, jsDisabled, onChange }: { label: string; value: HookLanguage; jsDisabled?: string | null; onChange: (language: HookLanguage) => void }) {
  return (
    <>
      <LanguageChips label={label} value={value} jsDisabled={jsDisabled} onChange={onChange} />
      {jsDisabled && (
        <span className="pgrid__lang-why" title={`Solo C#: ${jsDisabled}`}>
          solo C#
        </span>
      )}
    </>
  );
}

function LanguageChips({ label, value, jsDisabled, onChange }: { label: string; value: HookLanguage; jsDisabled?: string | null; onChange: (language: HookLanguage) => void }) {
  return (
    <span role="radiogroup" aria-label={label} className="pgrid__lang">
      {(['csharp', 'javascript'] as const).map((language) => {
        const disabled = language === 'javascript' && !!jsDisabled;
        return (
          <button
            key={language}
            type="button"
            role="radio"
            aria-checked={value === language}
            disabled={disabled}
            title={disabled ? `Solo C#: ${jsDisabled}` : language === 'csharp' ? 'Hook en C# (csharp/shared.cs)' : 'Hook en JavaScript (una librería del paquete)'}
            className={['pgrid__lang-chip', value === language ? 'pgrid__lang-chip--on' : ''].filter(Boolean).join(' ')}
            data-language={language}
            onClick={() => onChange(language)}
          >
            {language === 'csharp' ? 'C#' : 'JS'}
          </button>
        );
      })}
    </span>
  );
}

/** ¿El doble clic nace en la fila y no sobre uno de sus controles? (el diálogo se pinta en el body, pero sus eventos suben por el árbol de React). */
function plainDoubleClick(e: React.MouseEvent<HTMLElement>): boolean {
  return e.currentTarget.contains(e.target as Node) && !(e.target as Element).closest('button, input, select, textarea, a');
}

function SlotRow({ slot, controlId, values, registered, hooks, scriptFunctions, codeDialog: CodeDialog, baseName, stepSchemas, tabIndex, onChange }: SlotRowProps) {
  const rowRef = useRef<HTMLDivElement | null>(null);
  const { activated, activate, onBlur, reset } = useActivation(rowRef, 'select');
  const [codeOpen, setCodeOpen] = useState(false);
  const aggregate = aggregateValues(values);
  const value = editorValue(aggregate) as string | undefined;
  const bound = aggregate.state !== 'absent';
  const jsAllowed = (slot.languages ?? ['csharp']).includes('javascript');
  // El lenguaje lo dice el nombre enlazado; uno libre empieza en C#. Cambiarlo solo cambia lo que se ofrece: el enlace sigue hasta elegir otro.
  const [language, setLanguage] = useState<HookLanguage>(() => (jsAllowed ? languageOfName(value) : 'csharp'));
  const [boundValue, setBoundValue] = useState(value);
  if (boundValue !== value) {
    setBoundValue(value);
    if (value !== undefined) setLanguage(jsAllowed ? languageOfName(value) : 'csharp');
  }
  const compatible =
    language === 'javascript'
      ? scriptFunctions.map((f) => ({ name: f.name, label: `${f.name} (${f.source === 'package' ? 'paquete' : f.source})` }))
      : hooks.filter((h) => slotAccepts(slot, h.signature, sameSignature)).map((h) => ({ name: h.name, label: h.name }));
  const stale =
    value !== undefined && !compatible.some((h) => h.name === value)
      ? languageOfName(value) === 'javascript'
        ? scriptFunctions.some((f) => f.name === value)
          ? `${value} (JavaScript)`
          : `${value} (no encontrada)`
        : registered.some((h) => h.name === value && h.kind === 'hook')
          ? language === 'javascript'
            ? `${value} (C#)`
            : `${value} (firma incompatible)`
          : `${value} (no registrado)`
      : null;
  const info = value !== undefined ? registered.find((h) => h.name === value) : undefined;

  return (
    <div
      role="row"
      aria-level={1}
      ref={rowRef}
      data-row-key={slotKey(slot.name)}
      data-slot={slot.name}
      data-modified={bound ? 'true' : undefined}
      data-mixed={aggregate.state === 'mixed' ? 'true' : undefined}
      tabIndex={tabIndex}
      className={['pgrid__row', bound ? 'pgrid__row--modified' : ''].filter(Boolean).join(' ')}
      onKeyDown={(e) => e.key === 'Escape' && reset()}
      onBlur={onBlur}
      onDoubleClick={(e) => CodeDialog && plainDoubleClick(e) && setCodeOpen(true)}
    >
      <div role="rowheader" className="pgrid__name" title={slot.description}>
        <label htmlFor={controlId}>{slot.name}</label>
      </div>
      <div role="gridcell" className="pgrid__value">
        <div className="pgrid__editor">
          {aggregate.state === 'mixed' && !activated ? (
            <MixedCell id={controlId} onActivate={activate} />
          ) : (
            <select id={controlId} value={value ?? ''} onChange={(e) => onChange(e.target.value === '' ? undefined : e.target.value)}>
              <option value="">(ninguno)</option>
              {stale && <option value={value}>{stale}</option>}
              {compatible.map((h) => (
                <option key={h.name} value={h.name}>
                  {h.label}
                </option>
              ))}
            </select>
          )}
          <LanguageSwitch label={`Lenguaje de ${slot.name}`} value={language} jsDisabled={jsAllowed ? null : (slot.jsUnsupported ?? 'el slot no admite JavaScript.')} onChange={setLanguage} />
          {CodeDialog && (
            <EllipsisButton
              label={`Código de ${slot.name}`}
              title={language === 'javascript' ? 'Código del hook en una librería JavaScript del paquete (doble clic en la fila)' : 'Código del hook en csharp/shared.cs (doble clic en la fila)'}
              onClick={() => setCodeOpen(true)}
            />
          )}
          <RemoveSlot>
            {bound && (
              <Button size="sm" variant="ghost" className="pgrid__remove" aria-label={`Quitar ${slot.name}`} title="Quitar: el slot queda sin hook" onClick={() => onChange(undefined)}>
                Quitar
              </Button>
            )}
          </RemoveSlot>
        </div>
      </div>
      {codeOpen && CodeDialog && (
        <CodeDialog
          slot={slot}
          language={language}
          {...(value !== undefined && languageOfName(value) === language ? { hookName: value } : {})}
          {...(info && languageOfName(value) === language ? { info } : {})}
          {...(stepSchemas ? { schemas: stepSchemas } : {})}
          mixed={aggregate.state === 'mixed'}
          baseName={baseName}
          onBind={onChange}
          onClose={() => setCodeOpen(false)}
        />
      )}
    </div>
  );
}

interface ListOption {
  value: string;
  label: string;
  signature?: string;
  source?: string;
  info?: HookInfoDto;
  /** `js`: función JavaScript (va en el grupo «JavaScript» del desplegable). */
  group?: 'js';
}

interface ListRowProps {
  name: ListName;
  controlId: string;
  values: (string[] | undefined)[];
  tabIndex: number;
  options: ListOption[];
  codeDialog: ComponentType<HookCodeDialogProps> | undefined;
  baseName: string;
  stepSchemas?: { output?: string; input?: string };
  onChange: (next: string[] | undefined) => void;
}

function ListRow({ name, controlId, values, tabIndex, options, codeDialog, baseName, stepSchemas, onChange }: ListRowProps) {
  const [open, setOpen] = useState(false);
  const aggregate = aggregateValues(values);
  const names = (editorValue(aggregate) as string[] | undefined) ?? [];
  const has = aggregate.state !== 'absent';
  const noun = name === 'validators' ? ['validador', 'validadores'] : ['validador de resultado', 'validadores de resultado'];
  const summary = aggregate.state === 'mixed' ? '(varios valores)' : aggregate.state === 'uniform' ? `${names.length} ${names.length === 1 ? noun[0] : noun[1]}` : '(ninguno)';

  return (
    <div
      role="row"
      aria-level={1}
      data-row-key={listKey(name)}
      data-list={name}
      data-modified={has ? 'true' : undefined}
      data-mixed={aggregate.state === 'mixed' ? 'true' : undefined}
      tabIndex={tabIndex}
      className={['pgrid__row', has ? 'pgrid__row--modified' : ''].filter(Boolean).join(' ')}
      onDoubleClick={(e) => plainDoubleClick(e) && setOpen(true)}
    >
      <div role="rowheader" className="pgrid__name">
        <label htmlFor={controlId}>{name}</label>
      </div>
      <div role="gridcell" className="pgrid__value">
        <div className="pgrid__editor">
          <SummaryText text={summary} placeholder={!has || aggregate.state === 'mixed'} {...(aggregate.state === 'uniform' ? { title: names.join(', ') } : {})} />
          <EllipsisButton id={controlId} label={`Editar ${name}`} onClick={() => setOpen(true)} />
          <RemoveSlot>
            {has && (
              <Button size="sm" variant="ghost" className="pgrid__remove" aria-label={`Quitar ${name}`} title="Vaciar la lista" onClick={() => onChange(undefined)}>
                Quitar
              </Button>
            )}
          </RemoveSlot>
        </div>
      </div>
      {open && (
        <ListDialog
          name={name}
          initial={names}
          mixed={aggregate.state === 'mixed'}
          options={options}
          codeDialog={codeDialog}
          baseName={baseName}
          stepSchemas={stepSchemas}
          onAccept={(next) => onChange(next.length > 0 ? next : undefined)}
          onClose={() => setOpen(false)}
        />
      )}
    </div>
  );
}

interface ListDialogProps {
  name: ListName;
  initial: string[];
  mixed: boolean;
  options: ListOption[];
  codeDialog: ComponentType<HookCodeDialogProps> | undefined;
  baseName: string;
  stepSchemas?: { output?: string; input?: string };
  onAccept: (names: string[]) => void;
  onClose: () => void;
}

const KIND_OF: Record<ListName, 'stepValidator' | 'resultValidator'> = { validators: 'stepValidator', resultValidators: 'resultValidator' };

/**
 * Diálogo de una lista de validadores: la lista ordenable sobre una copia; Aceptar escribe una vez, Cancelar descarta. El selector C# | JS
 * decide qué se ofrece en «Añadir…» y en qué lenguaje se crea un stub nuevo («Crear stub», que al aceptarlo lo añade a la lista).
 */
function ListDialog({ name, initial, mixed, options, codeDialog: CodeDialog, baseName, stepSchemas, onAccept, onClose }: ListDialogProps) {
  const [names, setNames] = useState(initial);
  const [touched, setTouched] = useState(false);
  const [code, setCode] = useState<{ name?: string; language: HookLanguage } | null>(null);
  const [language, setLanguage] = useState<HookLanguage>(() => (initial.length > 0 && initial.every((n) => languageOfName(n) === 'javascript') ? 'javascript' : 'csharp'));
  const change = (next: string[]) => {
    setNames(next);
    setTouched(true);
  };
  const codeOption = options.find((o) => o.value === code?.name);
  const shown = options.filter((o) => (o.group === 'js') === (language === 'javascript') || (o.value.startsWith(SCHEMA_PREFIX) && language === 'csharp'));
  return (
    <EditDialog
      title={name}
      onCancel={onClose}
      onAccept={() => {
        if (touched) onAccept(names);
        onClose();
      }}
    >
      <p className="pgrid-dialog__hint">{LIST_HINTS[name]}</p>
      {mixed && (
        <p className="pgrid-dialog__hint inspector-warning" role="note">
          La lista difiere entre los steps seleccionados. Al aceptar, la que dejes aquí se escribe en todos.
        </p>
      )}
      <div className="pgrid__list-tools">
        <LanguageSwitch label={`Lenguaje de ${name}`} value={language} onChange={setLanguage} />
        {CodeDialog && (
          <Button size="sm" onClick={() => setCode({ language })} title={language === 'javascript' ? 'Crea la función en una librería JavaScript del paquete y la añade' : 'Crea el método en csharp/shared.cs y lo añade'}>
            Crear stub
          </Button>
        )}
      </div>
      <NameListEditor
        label={name}
        names={names}
        options={options}
        addable={shown}
        onChange={change}
        {...(CodeDialog ? { onCode: (n: string) => setCode({ name: n, language: languageOfName(n) }) } : {})}
      />
      {CodeDialog && code !== null && (
        <CodeDialog
          validatorKind={KIND_OF[name]}
          language={code.language}
          {...(code.name !== undefined ? { hookName: code.name } : {})}
          {...(codeOption?.info ? { info: codeOption.info } : {})}
          {...(stepSchemas ? { schemas: stepSchemas } : {})}
          baseName={baseName}
          onBind={(bound) => !names.includes(bound) && change([...names, bound])}
          onClose={() => setCode(null)}
        />
      )}
    </EditDialog>
  );
}

/**
 * Lista ordenable de nombres: añadir (desplegable, con lo de `addable`), subir, bajar y quitar. Un nombre fuera de `options` sale «(no
 * registrado)» («(no encontrada)» si es `js:`). «Código» abre el de un validador de la unidad C# o de una función JavaScript del paquete.
 */
function NameListEditor({
  label,
  names,
  options,
  addable = options,
  onChange,
  onCode,
}: {
  label: string;
  names: string[];
  options: ListOption[];
  addable?: ListOption[];
  onChange: (names: string[]) => void;
  onCode?: (name: string) => void;
}) {
  const known = new Set(options.map((o) => o.value));
  const available = addable.filter((o) => !names.includes(o.value));
  const availableJs = available.filter((o) => o.group === 'js');
  const move = (from: number, to: number) => {
    const next = [...names];
    const [item] = next.splice(from, 1);
    next.splice(to, 0, item!);
    onChange(next);
  };
  return (
    <div className="inspector-list" role="group" aria-label={label}>
      {names.map((n, i) => (
        <div key={n} className="inspector-list__row">
          <span className="inspector-mono inspector-list__name" title={options.find((o) => o.value === n)?.signature}>
            {known.has(n) ? n : n.startsWith(JS_PREFIX) ? `${n} (no encontrada)` : `${n} (no registrado)`}
          </span>
          {onCode && (options.find((o) => o.value === n)?.source?.startsWith('unit:') || options.find((o) => o.value === n)?.source === 'package') && (
            <Button
              size="sm"
              variant="ghost"
              aria-label={`Código de ${n}`}
              title={n.startsWith(JS_PREFIX) ? 'Ver el código en su librería JavaScript' : 'Ver el código en csharp/shared.cs'}
              onClick={() => onCode(n)}
            >
              Código
            </Button>
          )}
          <Button size="sm" variant="ghost" aria-label={`Subir ${n}`} disabled={i === 0} onClick={() => move(i, i - 1)}>
            ↑
          </Button>
          <Button size="sm" variant="ghost" aria-label={`Bajar ${n}`} disabled={i === names.length - 1} onClick={() => move(i, i + 1)}>
            ↓
          </Button>
          <Button size="sm" variant="ghost" aria-label={`Quitar ${n}`} onClick={() => onChange(names.filter((x) => x !== n))}>
            ×
          </Button>
        </div>
      ))}
      <select aria-label={`Añadir a ${label}`} value="" disabled={available.length === 0} onChange={(e) => e.target.value !== '' && onChange([...names, e.target.value])}>
        <option value="">{available.length === 0 ? '(no hay más)' : 'Añadir…'}</option>
        {available
          .filter((o) => o.group !== 'js')
          .map((o) => (
            <option key={o.value} value={o.value}>
              {o.label}
            </option>
          ))}
        {availableJs.length > 0 && (
          <optgroup label="JavaScript">
            {availableJs.map((o) => (
              <option key={o.value} value={o.value}>
                {o.label}
              </option>
            ))}
          </optgroup>
        )}
      </select>
    </div>
  );
}
