import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent } from "react";
import { defaultLabels, type Labels } from "../labels.ts";

/**
 * Una entrada del menú `/` del cuadro de mensaje: un comando, una skill o un agente que el usuario puede llamar, u otra clase
 * que defina el anfitrión (se pinta en una sección con el nombre de la clase).
 */
export interface SlashEntry {
  kind: "command" | "skill" | "agent" | (string & {});
  /** Sin la barra: `help`, `create-agent`. */
  name: string;
  description: string;
  /** Cómo se escribe, con sus argumentos: `/create-agent <descripción>`. Se muestra como pista. */
  usage?: string | null;
  /**
   * Etiqueta libre por la que el anfitrión agrupa las entradas de una sección (con subcabecera). Los agentes del servidor
   * traen `"catalog" | "library" | "conversation"`; esas tres salen primero y en ese orden, después las demás por orden
   * alfabético y al final las que no traen grupo.
   */
  group?: string | null;
}

/** Máximo de entradas visibles por sección del menú `/`; el resto se despliega con la fila «N más». */
export const SLASH_SECTION_LIMIT = 5;

/** Opciones de `useSlashMenu` (se pueden ir ampliando sin romper a nadie). */
export interface SlashMenuOptions {
  /** Entradas visibles por sección antes de «N más»; por defecto `SLASH_SECTION_LIMIT`. */
  sectionLimit?: number;
}

/** Sin mayúsculas ni acentos, para comparar lo escrito con nombres y descripciones. */
const fold = (s: string) => s.normalize("NFD").replace(/[\u0300-\u036f]/g, "").toLowerCase();

/**
 * Las entradas que encajan con lo escrito tras la barra: primero las que empiezan por ello (por nombre), después las que lo
 * contienen en el nombre o en la descripción. Sin texto, todas, en su orden.
 */
export function filterSlashEntries(entries: readonly SlashEntry[], query: string): SlashEntry[] {
  const q = fold(query.trim());
  if (q === "") return [...entries];
  const prefix = entries.filter((e) => fold(e.name).startsWith(q));
  const text = entries.filter((e) => !prefix.includes(e) && (fold(e.name).includes(q) || fold(e.description).includes(q)));
  return [...prefix, ...text];
}

/** Lo que se está escribiendo tras la barra (`/cre` → `cre`), o null si el texto no es un nombre a medio escribir. */
const queryOf = (text: string) => /^\/(\S*)$/.exec(text)?.[1] ?? null;

/** Un tramo de entradas con la misma etiqueta `group` dentro de una sección (`title` null: sin subcabecera). */
interface SlashSubgroup {
  key: string;
  title: string | null;
  entries: SlashEntry[];
}

interface SlashSection {
  kind: string;
  title: string;
  subgroups: SlashSubgroup[];
  total: number;
}

const KIND_ORDER = ["command", "skill", "agent"];
const GROUP_ORDER = ["catalog", "library", "conversation"];

const groupRank = (g: string | null | undefined) => (!g ? GROUP_ORDER.length + 1 : GROUP_ORDER.indexOf(g) >= 0 ? GROUP_ORDER.indexOf(g) : GROUP_ORDER.length);

function kindTitle(kind: string, l: Labels): string {
  return kind === "command" ? l.slashSectionCommands : kind === "skill" ? l.slashSectionSkills : kind === "agent" ? l.slashSectionAgents : kind;
}

function groupTitle(group: string, l: Labels): string {
  if (group === "catalog") return l.slashGroupCatalog;
  if (group === "library") return l.slashGroupLibrary;
  if (group === "conversation") return l.slashGroupConversation;
  return l.slashGroup ? l.slashGroup(group) : group;
}

/**
 * Reparte las entradas ya filtradas en secciones: comandos, skills, agentes y después cada otra clase por orden de aparición.
 * Dentro de una sección con entradas con `group` se ordena (estable) por grupo y se parte en subgrupos. Sin secciones vacías.
 */
function buildSections(items: readonly SlashEntry[], l: Labels): SlashSection[] {
  const byKind = new Map<string, SlashEntry[]>();
  for (const e of items) {
    const list = byKind.get(e.kind);
    if (list) list.push(e);
    else byKind.set(e.kind, [e]);
  }
  const kinds = [...KIND_ORDER.filter((k) => byKind.has(k)), ...[...byKind.keys()].filter((k) => !KIND_ORDER.includes(k))];
  return kinds.map((kind) => {
    let list = byKind.get(kind)!;
    const grouped = list.some((e) => !!e.group);
    if (grouped) {
      list = [...list].sort((a, b) => {
        const d = groupRank(a.group) - groupRank(b.group);
        return d !== 0 ? d : groupRank(a.group) === GROUP_ORDER.length ? a.group!.localeCompare(b.group!) : 0;
      });
    }
    const subgroups: SlashSubgroup[] = [];
    for (const e of list) {
      const g = grouped && e.group ? e.group : "";
      const last = subgroups[subgroups.length - 1];
      if (last && last.key === g) last.entries.push(e);
      else subgroups.push({ key: g, title: g ? groupTitle(g, l) : null, entries: [e] });
    }
    return { kind, title: kindTitle(kind, l), subgroups, total: list.length };
  });
}

/** Una fila seleccionable del menú, en orden visual: una entrada, o «N más» / «Mostrar menos» de una sección. */
type SlashRow =
  | { type: "entry"; entry: SlashEntry }
  | { type: "more"; kind: string; hidden: number }
  | { type: "less"; kind: string; collapseTo: number };

interface SlashView {
  section: SlashSection;
  /** Por subgrupo, las entradas visibles con su índice de fila. */
  subgroups: { sub: SlashSubgroup; rows: { entry: SlashEntry; index: number }[] }[];
  /** Fila «N más» o «Mostrar menos» del final de la sección, si la hay. */
  tail: { row: SlashRow; index: number } | null;
}

/** Aplica el tope por sección y numera las filas seleccionables en orden visual. */
function buildView(sections: readonly SlashSection[], limit: number, expanded: readonly string[]): { views: SlashView[]; rows: SlashRow[] } {
  const rows: SlashRow[] = [];
  const views = sections.map<SlashView>((section) => {
    const open = expanded.includes(section.kind);
    const start = rows.length;
    let room = open ? Infinity : limit;
    const subgroups: SlashView["subgroups"] = [];
    for (const sub of section.subgroups) {
      if (room <= 0) break;
      const shown = sub.entries.slice(0, room);
      room -= shown.length;
      subgroups.push({ sub, rows: shown.map((entry) => { rows.push({ type: "entry", entry }); return { entry, index: rows.length - 1 }; }) });
    }
    let tail: SlashView["tail"] = null;
    if (section.total > limit) {
      const row: SlashRow = open ? { type: "less", kind: section.kind, collapseTo: start + limit } : { type: "more", kind: section.kind, hidden: section.total - limit };
      rows.push(row);
      tail = { row, index: rows.length - 1 };
    }
    return { section, subgroups, tail };
  });
  return { views, rows };
}

export interface SlashMenuState {
  /** El menú está a la vista (con entradas o con el aviso de que nada coincide). */
  open: boolean;
  /** Atributos ARIA del cuadro de texto (combobox), para esparcirlos en él; vacío sin `entries`. */
  inputProps: Record<string, string | boolean | undefined>;
  /** Teclas del menú, desde el `onKeyDown` del cuadro; true si la ha consumido (el cuadro no debe enviar ni hacer nada más). */
  onKeyDown(e: KeyboardEvent<HTMLTextAreaElement>): boolean;
  /**
   * Lo que se pinta junto al cuadro, dentro de un contenedor con `position: relative` (la lista flota encima): la región
   * `role="status"` que anuncia los resultados, siempre presente, y la lista cuando está abierta. Null sin `entries`.
   */
  menu: React.ReactNode;
}

/** El texto de la región viva: cuántas entradas hay o que nada coincide; vacío con el menú cerrado. */
function announce(open: boolean, count: number, labels: Labels): string {
  if (!open) return "";
  if (count === 0) return labels.slashNoMatch;
  return labels.slashResults ? labels.slashResults(count) : (count === 1 ? labels.slashResultsOne : labels.slashResultsMany).replace("{n}", String(count));
}

/**
 * Menú `/` de un cuadro de texto: se abre al escribir `/` al principio, filtra mientras se escribe el nombre y, al elegir,
 * deja `/nombre ` en el cuadro para que el usuario escriba los argumentos. Sin `entries` no hace nada.
 *
 * La lista sale en secciones con cabecera (comandos, skills, agentes y después cada otra clase); las entradas con `group`
 * se subagrupan; cada sección enseña como mucho `SLASH_SECTION_LIMIT` entradas y una fila «N más» que la despliega. El texto
 * escrito filtra entre todas, también las que quedan tras el tope.
 *
 * Es lo que usa el cuadro de ChatView; un anfitrión con su propio `composer` lo usa en su componente (recibe las entradas en
 * `ChatComposerApi.slashEntries`): esparce `inputProps` en su textarea, llama a `onKeyDown` desde el suyo y pinta `menu`.
 */
export function useSlashMenu(entries: readonly SlashEntry[] | undefined, text: string, setText: (t: string) => void, labels?: Partial<Labels>, options?: SlashMenuOptions): SlashMenuState {
  const l = useMemo<Labels>(() => ({ ...defaultLabels, ...labels }), [labels]);
  const limit = Math.max(1, options?.sectionLimit ?? SLASH_SECTION_LIMIT);
  const listId = useId();
  const query = entries && entries.length > 0 ? queryOf(text) : null;
  const items = useMemo(() => (query === null || !entries ? [] : filterSlashEntries(entries, query)), [entries, query]);
  const sections = useMemo(() => buildSections(items, l), [items, l]);
  const [active, setActive] = useState(0);
  // Esc cierra el menú para el texto de ese momento; cualquier cambio del texto lo olvida (volver a ese texto lo abre).
  const [dismissed, setDismissed] = useState<string | null>(null);
  if (dismissed !== null && dismissed !== text) setDismissed(null);
  const open = query !== null && dismissed !== text;
  // Secciones desplegadas: se olvidan al cambiar lo escrito y al cerrar el menú.
  const expandKey = `${open ? 1 : 0}|${query}`;
  const [expandedState, setExpandedState] = useState<{ key: string; kinds: string[] }>({ key: expandKey, kinds: [] });
  if (expandedState.key !== expandKey) setExpandedState({ key: expandKey, kinds: [] });
  const expanded = expandedState.key === expandKey ? expandedState.kinds : [];
  const { views, rows } = useMemo(() => buildView(sections, limit, expanded), [sections, limit, expanded]);
  useEffect(() => setActive(0), [query]);
  const current = open && rows.length > 0 ? Math.min(active, rows.length - 1) : -1;
  const listRef = useRef<HTMLUListElement>(null);
  useEffect(() => {
    if (current < 0) return;
    const el = listRef.current?.querySelector<HTMLElement>(`[data-index="${current}"]`);
    // jsdom no implementa scrollIntoView.
    if (el && typeof el.scrollIntoView === "function") el.scrollIntoView({ block: "nearest" });
  }, [current]);

  if (!entries) return { open: false, inputProps: {}, onKeyDown: () => false, menu: null };

  const optionId = (i: number) => `${listId}-o${i}`;
  const choose = (entry: SlashEntry) => {
    setText(`/${entry.name} `);
    setDismissed(null);
  };
  // «N más» despliega la sección (la selección se queda en el índice: ahí empiezan las entradas reveladas); «Mostrar menos» la pliega.
  const toggle = (row: Extract<SlashRow, { type: "more" | "less" }>) => {
    if (row.type === "more") {
      setExpandedState({ key: expandKey, kinds: [...expanded, row.kind] });
    } else {
      setExpandedState({ key: expandKey, kinds: expanded.filter((k) => k !== row.kind) });
      setActive(row.collapseTo);
    }
  };
  const activate = (row: SlashRow) => (row.type === "entry" ? choose(row.entry) : toggle(row));
  const onKeyDown = (e: KeyboardEvent<HTMLTextAreaElement>) => {
    if (!open || e.nativeEvent.isComposing) return false;
    switch (e.key) {
      case "ArrowDown":
      case "ArrowUp":
        if (rows.length === 0) return false;
        e.preventDefault();
        setActive((i) => (Math.min(i, rows.length - 1) + (e.key === "ArrowDown" ? 1 : rows.length - 1)) % rows.length);
        return true;
      case "Enter":
      case "Tab": {
        if (current < 0 || e.shiftKey) return false;
        const row = rows[current]!;
        // El nombre ya está completo: Enter lo envía tal cual (Tab sigue añadiendo el espacio de los argumentos).
        if (e.key === "Enter" && row.type === "entry" && row.entry.name === query) return false;
        e.preventDefault();
        activate(row);
        return true;
      }
      case "Escape":
        // Consumida: no debe cerrar también el diálogo o el panel que contiene el cuadro.
        e.preventDefault();
        e.stopPropagation();
        setDismissed(text);
        return true;
      default:
        return false;
    }
  };

  const inputProps = {
    role: "combobox",
    "aria-multiline": true,
    "aria-autocomplete": "list" as const,
    "aria-haspopup": "listbox" as const,
    "aria-expanded": open,
    "aria-controls": open ? listId : undefined,
    "aria-activedescendant": current >= 0 ? optionId(current) : undefined,
  };

  const optionProps = (index: number) => ({
    id: optionId(index),
    "data-index": index,
    role: "option" as const,
    "aria-selected": index === current,
    onMouseMove: () => index !== current && setActive(index),
  });

  const renderEntry = ({ entry, index }: { entry: SlashEntry; index: number }) => (
    <li
      key={`${entry.kind}:${entry.name}`}
      {...optionProps(index)}
      className={index === current ? "atc-slash-item is-active" : "atc-slash-item"}
      // mousedown y no click: el cuadro de texto no pierde el foco.
      onMouseDown={(e) => {
        e.preventDefault();
        choose(entry);
      }}
    >
      <span className="atc-slash-line">
        <span className="atc-slash-name">/{entry.name}</span>
        {/* La sección ya dice si es comando, skill o agente: el distintivo solo queda para las demás clases. */}
        {!KIND_ORDER.includes(entry.kind) && <span className="atc-slash-kind" data-kind={entry.kind}>{entry.kind}</span>}
      </span>
      <span className="atc-slash-desc">{entry.description}</span>
      {entry.usage && <code className="atc-slash-usage">{entry.usage}</code>}
    </li>
  );

  const renderTail = ({ row, index }: NonNullable<SlashView["tail"]>) => {
    if (row.type === "entry") return null;
    return (
      <li
        key={`${row.type}:${row.kind}`}
        {...optionProps(index)}
        data-action={row.type}
        className={index === current ? "atc-slash-more is-active" : "atc-slash-more"}
        onMouseDown={(e) => {
          e.preventDefault();
          toggle(row);
        }}
      >
        {row.type === "more" ? l.slashMore.replace("{n}", String(row.hidden)) : l.slashLess}
      </li>
    );
  };

  const list = open ? (
    <div className="atc-slash">
      <ul ref={listRef} id={listId} role="listbox" aria-label={l.slashMenu} className="atc-slash-list">
        {views.map((view, v) => {
          const headId = `${listId}-s${v}`;
          const grouped = view.subgroups.some((g) => g.sub.title !== null);
          return (
            <li key={view.section.kind} role="presentation" className="atc-slash-section">
              <div id={headId} className="atc-slash-header" data-kind={view.section.kind}>{view.section.title}</div>
              <ul role="group" aria-labelledby={headId} className="atc-slash-group">
                {grouped
                  ? view.subgroups.map((g, s) =>
                      g.sub.title === null ? (
                        g.rows.map(renderEntry)
                      ) : (
                        <li key={`g:${g.sub.key}`} role="presentation" className="atc-slash-subsection">
                          <div id={`${headId}-g${s}`} className="atc-slash-subheader">{g.sub.title}</div>
                          <ul role="group" aria-labelledby={`${headId}-g${s}`} className="atc-slash-group">{g.rows.map(renderEntry)}</ul>
                        </li>
                      ),
                    )
                  : view.subgroups.flatMap((g) => g.rows).map(renderEntry)}
                {view.tail && renderTail(view.tail)}
              </ul>
            </li>
          );
        })}
      </ul>
      {items.length === 0 ? <p className="atc-slash-empty">{l.slashNoMatch}</p> : <p className="atc-slash-hint" aria-hidden="true">{l.slashHint}</p>}
    </div>
  ) : null;

  // La región viva está en el DOM antes de abrirse el menú: un lector de pantalla solo anuncia los cambios de una región que ya existía.
  const menu = (
    <>
      <span className="atc-sr" role="status" aria-live="polite">{announce(open, items.length, l)}</span>
      {list}
    </>
  );

  return { open, inputProps, onKeyDown, menu };
}
