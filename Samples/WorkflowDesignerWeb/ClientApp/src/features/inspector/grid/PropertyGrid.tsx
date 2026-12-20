// Rejilla de propiedades genérica (estilo Object Inspector de Delphi): nombre | valor, divisor arrastrable, categorías colapsables,
// filtro, descripción de la fila enfocada, «Quitar» por fila y edición de varios objetos a la vez. No conoce steps ni el documento:
// recibe descriptores de campo y los valores de cada objeto editado, y devuelve cambios por objeto.
//
// Props
//   fields          FieldDescriptor[]  Campos a mostrar. Con varios objetos, los comunes (`commonFields`, src/domain/commonFields.ts).
//   values          Record<string, JsonValue>[]  Propiedades de cada objeto editado (el elemento i es el objeto i); ≥ 1 elemento.
//   onChange        (name, changes: PropertyChange[]) => void  `changes` solo trae los objetos cuyo valor cambia (`{ index, value }`;
//                   value undefined = quitar). Con un objeto es `[{ index: 0, value }]`.
//   context         FieldContext       Listas del entorno que usan los editores (perfiles, prompts, tools…).
//   editors         GridEditors        Editores propios: `byName[nombre]` > `byKind[tipo]` > `FIELD_COMPONENTS[tipo]`.
//   errors          Record<string, string>  Error externo por propiedad; se pinta en la fila sin bloquear la navegación.
//   label           string             Nombre accesible de la rejilla (por defecto «Propiedades»).
//   defaultCollapsed FieldCategory[]   Categorías que empiezan colapsadas (por defecto, ninguna).
//   defaultSplit    number             % inicial de la columna de nombres (por defecto 38; límites 15-85).
//   onSplitChange   (percent) => void  Aviso al mover el divisor (para recordarlo fuera).
//   emptyMessage    string             Texto sin campos.
//   className       string
//
// Valores: ausente → el editor sale vacío (rige el defecto); uniforme → el valor; mixto → «(varios valores)» sin valor, y solo al
// activarlo (clic, Enter) aparece el editor, que parte vacío y escribe en todos los objetos. Negrita = algún objeto tiene la propiedad
// presente y distinta de su valor por defecto. Los editores se montan siempre (no hay modo «ver» y «editar» separados), y cada cambio
// se emite al momento; Esc devuelve la fila al valor que tenía al entrar y Enter lo da por bueno. Un valor inválido no bloquea el paso a otra fila.
//
// Dos columnas, como el Object Inspector de Delphi: nombre | valor, una línea por fila. Los campos simples (texto de una línea, número,
// casilla, enum, perfil) se editan en la celda. Los complejos (tools, código, prompts y textos largos, listas, mapas, JSON; `usesDialog`,
// ./summary.ts) enseñan un resumen de solo lectura y un botón «…» que abre un diálogo (`PropertyDialog`) con el editor de siempre; el
// doble clic en la fila hace lo mismo. En una casilla o un desplegable, el doble clic alterna / pasa al siguiente valor.
//
// Teclado: ↑/↓ cambian de fila (desde la fila o desde un campo de una línea), Inicio/Fin van a la primera/última, Enter o F2 entran al
// editor de la celda simple (en una celda de diálogo lo abren; en una categoría la pliegan/despliegan), → / ← despliegan/pliegan una
// categoría, Esc revierte la fila.
import { useId, useMemo, useRef, useState, type ComponentType, type CSSProperties, type KeyboardEvent } from 'react';
import type { JsonValue } from '../../../api/types';
import { aggregateValues, categoryOf, changesFor, editorValue, isModified, revertChanges, type FieldCategory, type ValueChange } from '../../../domain/commonFields';
import { Button } from '../../../shared/ui';
import { FIELD_COMPONENTS, type FieldContext, type FieldInputProps } from '../fields';
import type { FieldDescriptor, FieldKind } from '../schemaToFields';
import { DescriptionBar, EllipsisButton, FilterBox, MixedCell, Splitter, RemoveSlot, SummaryText, firstControl, matcher, rowOf, toggleSimpleCell, useRowFocus, useSplit } from './gridParts';
import { PropertyDialog, type PropertyDialogProps } from './PropertyDialog';
import { summarize, usesDialog } from './summary';

export type PropertyChange = ValueChange;

/** Editores que sustituyen a los de `FIELD_COMPONENTS`: por nombre de propiedad (gana) o por tipo de campo. */
export interface GridEditors {
  byKind?: Partial<Record<FieldKind, ComponentType<FieldInputProps>>>;
  byName?: Record<string, ComponentType<FieldInputProps>>;
}

export interface PropertyGridProps {
  /** Diálogos que sustituyen al `PropertyDialog` genérico, por tipo de campo (el de código de un step, el de los hooks). */
  dialogs?: Partial<Record<FieldKind, ComponentType<PropertyDialogProps>>>;
  fields: FieldDescriptor[];
  values: Record<string, JsonValue>[];
  onChange: (name: string, changes: PropertyChange[]) => void;
  context: FieldContext;
  editors?: GridEditors;
  errors?: Record<string, string>;
  label?: string;
  defaultCollapsed?: FieldCategory[];
  defaultSplit?: number;
  onSplitChange?: (percent: number) => void;
  emptyMessage?: string;
  className?: string;
}

/** Editor de un campo: el registro por nombre, el registro por tipo, o el de `FIELD_COMPONENTS`. */
export function resolveEditor(descriptor: FieldDescriptor, editors?: GridEditors): ComponentType<FieldInputProps> {
  return editors?.byName?.[descriptor.name] ?? editors?.byKind?.[descriptor.kind] ?? FIELD_COMPONENTS[descriptor.kind];
}

const CATEGORIES: { id: FieldCategory; title: string }[] = [
  { id: 'required', title: 'Obligatorias' },
  { id: 'optional', title: 'Opcionales' },
  { id: 'default', title: 'Con valor por defecto' },
  { id: 'other', title: 'Otras propiedades' },
];

const catKey = (id: FieldCategory) => `cat:${id}`;
const propKey = (name: string) => `prop:${name}`;

function describe(d: FieldDescriptor, count: number): string[] {
  const parts: string[] = [];
  if (d.description) parts.push(d.description);
  if (!d.known) parts.push('Propiedad que el esquema no declara; se conserva tal cual.');
  if (d.defaultValue !== undefined) parts.push(`Por defecto: ${JSON.stringify(d.defaultValue)}.`);
  if (d.literal) parts.push('Valor literal: no admite plantillas ({{ }}); se usa tal cual.');
  if (count > 1) parts.push(`Se escribe en los ${count} elementos seleccionados.`);
  return parts;
}

export function PropertyGrid({
  dialogs,
  fields,
  values,
  onChange,
  context,
  editors,
  errors,
  label = 'Propiedades',
  defaultCollapsed = [],
  defaultSplit = 38,
  onSplitChange,
  emptyMessage = 'No hay propiedades.',
  className,
}: PropertyGridProps) {
  const baseId = useId();
  const bodyRef = useRef<HTMLDivElement | null>(null);
  const [split, setSplit] = useSplit(defaultSplit, onSplitChange);
  const [filter, setFilter] = useState('');
  const [collapsed, setCollapsed] = useState<ReadonlySet<FieldCategory>>(() => new Set(defaultCollapsed));
  const { active, rootRef, handleNavigation, onFocus: trackFocus, focusRow } = useRowFocus();

  // Lo último que renderizó la rejilla, para los manejadores de teclado y foco (que no se recrean con cada valor).
  const latest = useRef({ values, onChange });
  latest.current = { values, onChange };
  const snapshot = useRef<{ key: string; name: string; values: (JsonValue | undefined)[] } | null>(null);
  const valuesOf = (name: string) => latest.current.values.map((v) => v[name]);

  const match = useMemo(() => matcher(filter), [filter]);
  const filtering = filter.trim() !== '';
  const groups = useMemo(
    () =>
      CATEGORIES.map((c) => ({ ...c, fields: fields.filter((f) => categoryOf(f) === c.id && match(f.name)) })).filter((g) => g.fields.length > 0),
    [fields, match],
  );
  const isOpen = (id: FieldCategory) => filtering || !collapsed.has(id);
  const rowKeys = groups.flatMap((g) => [catKey(g.id), ...(isOpen(g.id) ? g.fields.map((f) => propKey(f.name)) : [])]);
  const tabKey = active !== null && rowKeys.includes(active) ? active : rowKeys[0];
  const activeField = active?.startsWith('prop:') ? fields.find((f) => propKey(f.name) === active) : undefined;

  const toggle = (id: FieldCategory) =>
    setCollapsed((prev) => {
      const next = new Set(prev);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return next;
    });

  const onFocusIn = (e: React.FocusEvent<HTMLElement>) => {
    trackFocus(e);
    const row = rowOf(e.target);
    const key = row?.dataset.rowKey;
    if (!key?.startsWith('prop:')) return;
    if (snapshot.current?.key !== key) snapshot.current = { key, name: row!.dataset.property ?? '', values: valuesOf(row!.dataset.property ?? '') };
  };
  const onFocusOut = (e: React.FocusEvent<HTMLElement>) => {
    const row = rowOf(e.target);
    // El valor se da por bueno al salir de la fila; al moverse dentro de ella (p. ej. al botón «Quitar») se conserva el original.
    if (row && !row.contains(e.relatedTarget as Node | null)) snapshot.current = null;
  };

  const confirm = (row: HTMLElement) => {
    if (snapshot.current) snapshot.current = { ...snapshot.current, values: valuesOf(snapshot.current.name) };
    focusRow(row);
  };
  const revert = (row: HTMLElement): boolean => {
    const s = snapshot.current;
    if (!s) return false;
    const changes = revertChanges(valuesOf(s.name), s.values);
    if (changes.length > 0) latest.current.onChange(s.name, changes);
    focusRow(row);
    return true;
  };

  const onKeyDown = (e: KeyboardEvent<HTMLDivElement>) => {
    if (e.defaultPrevented || handleNavigation(e)) return;
    const row = rowOf(e.target);
    if (!row) return;
    const target = e.target as HTMLElement;
    const key = row.dataset.rowKey ?? '';
    if (key.startsWith('cat:')) {
      const id = key.slice(4) as FieldCategory;
      if (e.key === 'Enter' || e.key === ' ' || (e.key === 'ArrowRight' && !isOpen(id)) || (e.key === 'ArrowLeft' && isOpen(id))) {
        e.preventDefault();
        if (!filtering) toggle(id);
      }
      return;
    }
    if (e.key === 'Enter' || (e.key === 'F2' && target === row)) {
      if (target === row) {
        e.preventDefault();
        const control = firstControl(row);
        if (control?.classList.contains('pgrid__mixed') || control?.classList.contains('pgrid__ellipsis')) control.click();
        else control?.focus();
      } else if (target instanceof HTMLTextAreaElement ? e.ctrlKey || e.metaKey : target instanceof HTMLInputElement || target instanceof HTMLSelectElement) {
        e.preventDefault();
        confirm(row);
      }
    } else if (e.key === 'Escape') {
      const reverted = revert(row);
      if (target !== row) {
        e.stopPropagation();
        if (!reverted) focusRow(row);
      }
    }
  };

  const count = values.length;
  const style = { '--pgrid-split': `${split}%` } as CSSProperties;
  const descId = `${baseId}-desc`;

  return (
    <div className={['pgrid', className].filter(Boolean).join(' ')} style={style}>
      <div
        className="pgrid__toolbar"
        onKeyDown={(e) => {
          if (e.key === 'ArrowDown') {
            e.preventDefault();
            focusRow(rootRef.current?.querySelector<HTMLElement>('[data-row-key]') ?? undefined);
          }
        }}
      >
        <FilterBox value={filter} onChange={setFilter} />
      </div>
      <div className="pgrid__body" ref={bodyRef}>
        <div
          role="treegrid"
          aria-label={label}
          aria-describedby={descId}
          className="pgrid__grid"
          ref={rootRef}
          onKeyDown={onKeyDown}
          onFocus={onFocusIn}
          onBlur={onFocusOut}
        >
          {count === 0 || groups.length === 0 ? (
            <p className="pgrid__empty muted">{filtering ? 'Ninguna propiedad coincide con el filtro.' : emptyMessage}</p>
          ) : (
            groups.map((g) => {
              const open = isOpen(g.id);
              return (
                <div key={g.id} role="rowgroup" className="pgrid__group">
                  <div
                    role="row"
                    aria-level={1}
                    aria-expanded={open}
                    aria-label={`${g.title} (${g.fields.length})`}
                    data-row-key={catKey(g.id)}
                    data-category={g.id}
                    tabIndex={tabKey === catKey(g.id) ? 0 : -1}
                    className="pgrid__row pgrid__row--category"
                    onClick={() => !filtering && toggle(g.id)}
                  >
                    <div role="gridcell" className="pgrid__category-cell">
                      <span className="pgrid__category-toggle" aria-hidden="true">
                        {open ? '▾' : '▸'}
                      </span>
                      <span className="pgrid__category-title">{g.title}</span>
                      <span className="pgrid__category-count">{g.fields.length}</span>
                    </div>
                  </div>
                  {open &&
                    g.fields.map((d) => (
                      <GridRow
                        key={d.name}
                        descriptor={d}
                        values={values.map((v) => v[d.name])}
                        editor={resolveEditor(d, editors)}
                        dialog={dialogs?.[d.kind] ?? PropertyDialog}
                        context={context}
                        error={errors?.[d.name]}
                        controlId={`${baseId}-f${fields.indexOf(d)}`}
                        tabIndex={tabKey === propKey(d.name) ? 0 : -1}
                        onChange={(changes) => changes.length > 0 && onChange(d.name, changes)}
                      />
                    ))}
                </div>
              );
            })
          )}
        </div>
        {groups.length > 0 && <Splitter split={split} onSplit={setSplit} container={bodyRef} />}
      </div>
      <DescriptionBar id={descId} title={activeField?.name}>
        {activeField && describe(activeField, count).map((t) => <span key={t} className="pgrid__desc-part">{t}</span>)}
      </DescriptionBar>
    </div>
  );
}

interface GridRowProps {
  descriptor: FieldDescriptor;
  values: (JsonValue | undefined)[];
  editor: ComponentType<FieldInputProps>;
  dialog: ComponentType<PropertyDialogProps>;
  context: FieldContext;
  error: string | undefined;
  controlId: string;
  tabIndex: number;
  onChange: (changes: PropertyChange[]) => void;
}

function GridRow({ descriptor, values, editor: Editor, dialog: Dialog, context, error, controlId, tabIndex, onChange }: GridRowProps) {
  const [activated, setActivated] = useState(false);
  const [dialogOpen, setDialogOpen] = useState(false);
  const rowRef = useRef<HTMLDivElement | null>(null);
  // Mientras el botón «varios valores» cede su sitio al editor, el navegador puede avisar de una pérdida de foco que no es real.
  const activating = useRef(false);
  const aggregate = aggregateValues(values);
  const modified = isModified(values, descriptor);
  const value = editorValue(aggregate);
  const dialogKind = usesDialog(descriptor);
  const mixedPending = aggregate.state === 'mixed' && !activated;
  const templated = descriptor.literal && values.some((v) => typeof v === 'string' && v.includes('{{'));
  const errorId = `${controlId}-error`;
  const literalId = `${controlId}-literal`;
  const describedBy = [error ? errorId : undefined, templated ? literalId : undefined].filter(Boolean).join(' ') || undefined;

  const activate = () => {
    activating.current = true;
    setActivated(true);
    // El editor aparece en el siguiente pintado: se le da el foco cuando ya está.
    requestAnimationFrame(() => {
      rowRef.current?.querySelector<HTMLElement>('input, select, textarea')?.focus();
      activating.current = false;
    });
  };

  return (
    <div
      role="row"
      aria-level={2}
      ref={rowRef}
      data-row-key={propKey(descriptor.name)}
      data-property={descriptor.name}
      data-modified={modified ? 'true' : undefined}
      data-mixed={aggregate.state === 'mixed' ? 'true' : undefined}
      tabIndex={tabIndex}
      className={['pgrid__row', modified ? 'pgrid__row--modified' : '', error ? 'pgrid__row--invalid' : ''].filter(Boolean).join(' ')}
      onKeyDown={(e) => e.key === 'Escape' && setActivated(false)}
      onBlur={(e) => {
        if (!activating.current && !e.currentTarget.contains(e.relatedTarget as Node | null)) setActivated(false);
      }}
      onDoubleClick={(e) => {
        // Solo el doble clic que nace en la fila (el diálogo, pintado en el body, también sube por el árbol de React) y no sobre un control.
        const row = e.currentTarget;
        if (!row.contains(e.target as Node) || (e.target as Element).closest('button, input, select, textarea, a')) return;
        if (dialogKind) setDialogOpen(true);
        else if (!mixedPending) toggleSimpleCell(row);
      }}
    >
      <div role="rowheader" className="pgrid__name" title={descriptor.description}>
        <label htmlFor={controlId}>
          {descriptor.name}
          {descriptor.required && <span aria-hidden="true"> *</span>}
        </label>
      </div>
      <div role="gridcell" className="pgrid__value">
        <div className="pgrid__editor">
          {dialogKind ? (
            <>
              <SummaryText {...(aggregate.state === 'mixed' ? { text: '(varios valores)', placeholder: true } : summarize(descriptor, value, context))} />
              <EllipsisButton id={controlId} label={`Editar ${descriptor.name}`} described={describedBy} onClick={() => setDialogOpen(true)} />
            </>
          ) : mixedPending ? (
            <MixedCell id={controlId} onActivate={activate} described={describedBy} />
          ) : (
            <Editor
              descriptor={descriptor}
              value={value}
              onChange={(next) => onChange(changesFor(values, next))}
              control={{
                id: controlId,
                'aria-describedby': describedBy,
                ...(error ? { 'aria-invalid': true as const } : {}),
                ...(descriptor.required ? { 'aria-required': true as const } : {}),
              }}
              context={context}
            />
          )}
          <RemoveSlot>
            {aggregate.state !== 'absent' && (
              <Button
                size="sm"
                variant="ghost"
                className="pgrid__remove"
                aria-label={`Quitar ${descriptor.name}`}
                title={descriptor.known ? 'Quitar: vuelve al valor por defecto' : 'Quitar la propiedad del documento'}
                onClick={() => onChange(changesFor(values, undefined))}
              >
                Quitar
              </Button>
            )}
          </RemoveSlot>
        </div>
        {dialogOpen && (
          <Dialog descriptor={descriptor} values={values} editor={Editor} context={context} onCommit={onChange} onClose={() => setDialogOpen(false)} />
        )}
        {error && (
          <p id={errorId} className="ui-field__error pgrid__error" role="alert">
            {error}
          </p>
        )}
        {templated && (
          <p id={literalId} className="inspector-literal inspector-literal--bad pgrid__error" role="alert">
            Este valor lleva {'{{ }}'} y no se sustituirá: aquí no se admiten plantillas, y el step lo rechazará al ejecutar.
          </p>
        )}
      </div>
    </div>
  );
}
