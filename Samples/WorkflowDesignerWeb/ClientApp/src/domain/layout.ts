// Geometría del lienzo: tamaños de los nodos, contenedores que envuelven a sus hijos y posiciones. Cada caja puede traer una
// posición guardada (`layout.positions`, relativa a su padre, como en xyflow); las que no la traen reciben una automática (todas con
// dagre si no hay ninguna guardada; si no, un hueco libre tras las colocadas). Luego lo que se solapa se EMPUJA (desplegar un
// contenedor desplaza lo de debajo, o lo de la derecha en LR) con un cálculo derivado: nada de lo empujado se guarda, así que al
// plegar vuelve a su sitio. El orden de ejecución no depende de la geometría. Puro (sin React).
import { Graph, layout as dagreLayout } from '@dagrejs/dagre';
import type { ContainerSpecDto, StepNodeDto, WorkflowDocumentDto, WorkflowLayoutDto, XYPosition } from '../api/types';
import { slotsOf, type SlotRef } from './documentTree';
import { IMPLICIT_GROUP_TAG } from './ids';
import { pushApart, type Rect } from './geometry';

export const GRAPH_METRICS = {
  /** Caja compacta, casi cuadrada, estilo Talend: icono arriba y nombre debajo en 1-2 líneas (el detalle va en el tooltip). */
  stepWidth: 108,
  stepHeight: 80,
  /** Alto de un contenedor plegado: solo su cabecera. */
  collapsedHeight: 40,
  /** Ancho mínimo de un contenedor (plegado o con poco contenido): cabecera con plegador, nombre, tag y contador. */
  containerMinWidth: 230,
  /** Cabecera de un step contenedor (plegador, nombre y tag en una línea). */
  headerHeight: 34,
  /** Cabecera de una calle (nombre del contenedor o clave del caso). */
  laneHeaderHeight: 26,
  padding: 14,
  laneGap: 10,
  /** Tamaño mínimo del área de un hueco vacío, para poder soltar steps en él. */
  emptySlotWidth: 150,
  emptySlotHeight: 48,
  nodeSep: 28,
  rankSep: 44,
} as const;

/** Sentido del layout: arriba → abajo (por defecto) o izquierda → derecha (también el sentido en que se empuja al desplegar). */
export type LayoutDirection = 'TB' | 'LR';

/** Dirección del layout guardada en el `.layout.json` (ausente = `TB`). */
export function layoutDirection(layout: Pick<WorkflowLayoutDto, 'direction'> | null | undefined): LayoutDirection {
  return layout?.direction === 'LR' ? 'LR' : 'TB';
}

/** Busca los contenedores declarados por el catálogo para un tag (undefined = GroupStep implícito). */
export type ContainerSpecLookup = (tag: string) => readonly ContainerSpecDto[] | undefined;

export interface LayoutOptions {
  containerSpecs?: ContainerSpecLookup;
}

export interface SlotLayout {
  ref: SlotRef;
  /** Etiqueta para la calle: el nombre del contenedor o `contenedor: clave`. */
  label: string;
  execution: 'sequential' | 'parallel';
  steps: StepNodeDto[];
}

export interface StepBox {
  step: StepNodeDto;
  /** Posición efectiva (la que se dibuja), ya con lo empujado. */
  position: XYPosition;
  /** Posición antes de empujar: la guardada o, si no hay, la automática. Es lo que se guarda al «fijar» una caja sin tocarla. */
  basePosition: XYPosition;
  width: number;
  height: number;
  collapsed: boolean;
  /** Huecos del step (también si está plegado). */
  slots: SlotLayout[];
  /** Hijos colocados directamente en el step (un solo hueco de tipo lista). */
  children: StepBox[];
  /** Calles: varios huecos o uno de tipo mapa. */
  lanes: LaneBox[];
}

export interface LaneBox {
  slot: SlotLayout;
  position: XYPosition;
  width: number;
  height: number;
  children: StepBox[];
}

export interface DocumentLayout {
  steps: StepBox[];
}

/** Huecos de un step, completados con los contenedores de lista que declara el catálogo y aún no tiene. */
export function resolveSlots(step: StepNodeDto, lookup?: ContainerSpecLookup): SlotLayout[] {
  const specs = lookup?.(step.type ?? IMPLICIT_GROUP_TAG) ?? [];
  const specOf = (name: string) => specs.find((s) => s.name === name);
  const slots: SlotLayout[] = slotsOf(step).map(({ ref, steps }) => ({
    ref,
    label: ref.key === undefined ? ref.container : `${ref.container}: ${ref.key}`,
    execution: specOf(ref.container)?.execution ?? 'sequential',
    steps,
  }));
  for (const spec of specs) {
    if (spec.kind === 'list' && !(step.containers && spec.name in step.containers)) {
      slots.push({ ref: { stepId: step.id, container: spec.name }, label: spec.name, execution: spec.execution ?? 'sequential', steps: [] });
    }
  }
  return slots;
}

/** ¿El step se dibuja como contenedor? (tiene contenedores propios o el catálogo se los declara). */
export function isContainerStep(step: StepNodeDto, lookup?: ContainerSpecLookup): boolean {
  if (step.containers && Object.keys(step.containers).length > 0) return true;
  return (lookup?.(step.type ?? IMPLICIT_GROUP_TAG)?.length ?? 0) > 0 || step.type === undefined;
}

interface Sized {
  id: string;
  width: number;
  height: number;
}

/** Coloca con dagre y deja la esquina superior izquierda del conjunto en `origin`. */
function dagrePositions(items: Sized[], edges: [string, string][], origin: XYPosition, direction: LayoutDirection): Map<string, XYPosition> {
  const g = new Graph();
  g.setGraph({ rankdir: direction, nodesep: GRAPH_METRICS.nodeSep, ranksep: GRAPH_METRICS.rankSep, marginx: 0, marginy: 0 });
  g.setDefaultEdgeLabel(() => ({}));
  for (const item of items) g.setNode(item.id, { width: item.width, height: item.height });
  for (const [from, to] of edges) if (g.hasNode(from) && g.hasNode(to)) g.setEdge(from, to);
  dagreLayout(g);
  const raw = items.map((item) => {
    const n = g.node(item.id) as { x: number; y: number };
    return { id: item.id, x: n.x - item.width / 2, y: n.y - item.height / 2 };
  });
  const minX = Math.min(...raw.map((r) => r.x));
  const minY = Math.min(...raw.map((r) => r.y));
  return new Map(raw.map((r) => [r.id, { x: r.x - minX + origin.x, y: r.y - minY + origin.y }]));
}

class LayoutBuilder {
  private readonly collapsed: ReadonlySet<string>;
  private readonly direction: LayoutDirection;
  private readonly stored: Readonly<Record<string, XYPosition>>;

  constructor(
    layout: LayoutInput | null,
    private readonly options: LayoutOptions,
  ) {
    this.collapsed = new Set(layout?.collapsed ?? []);
    this.direction = layoutDirection(layout);
    this.stored = layout?.positions ?? {};
  }

  /**
   * Coloca una lista de steps hermanos con el tamaño real de cada uno (plegado o desplegado). Las cajas con posición guardada la
   * conservan; sin ninguna guardada se colocan todas con dagre a partir de `origin`; con algunas guardadas, las que faltan se
   * colocan con dagre entre ellas en el hueco libre que sigue a las colocadas (debajo del último hermano en TB, a su derecha en
   * LR). `origin` es también el mínimo de una caja dentro de un contenedor (no puede quedar bajo la cabecera); `inside` lo activa.
   */
  placeSiblings(steps: StepNodeDto[], edges: [string, string][], origin: XYPosition, inside = true): StepBox[] {
    const boxes = steps.map((step) => this.measure(step));
    if (boxes.length === 0) return boxes;
    const keep = (p: XYPosition): XYPosition => (inside ? { x: Math.max(origin.x, p.x), y: Math.max(origin.y, p.y) } : p);
    const placed = boxes.filter((b) => this.stored[b.step.id] !== undefined);
    const missing = boxes.filter((b) => this.stored[b.step.id] === undefined);
    for (const box of placed) box.basePosition = keep(this.stored[box.step.id]!);
    if (missing.length > 0) {
      const ids = new Set(missing.map((b) => b.step.id));
      const own = edges.filter(([from, to]) => ids.has(from) && ids.has(to));
      const auto = dagrePositions(missing.map((b) => ({ id: b.step.id, width: b.width, height: b.height })), own, placed.length === 0 ? origin : { x: 0, y: 0 }, this.direction);
      let at = { x: 0, y: 0 };
      if (placed.length > 0) {
        // Anclaje: el último hermano colocado que precede al primer step sin colocar (si no, el último colocado).
        const firstMissing = boxes.indexOf(missing[0]!);
        const anchor = [...boxes.slice(0, firstMissing)].reverse().find((b) => placed.includes(b)) ?? placed[placed.length - 1]!;
        const bottom = Math.max(...placed.map((b) => b.basePosition.y + b.height));
        const right = Math.max(...placed.map((b) => b.basePosition.x + b.width));
        at = this.direction === 'TB' ? { x: anchor.basePosition.x, y: bottom + GRAPH_METRICS.rankSep } : { x: right + GRAPH_METRICS.rankSep, y: anchor.basePosition.y };
      }
      for (const box of missing) {
        const p = auto.get(box.step.id)!;
        box.basePosition = { x: p.x + at.x, y: p.y + at.y };
      }
    }
    const pushed = pushApart(boxes.map((b): Rect => ({ ...b.basePosition, width: b.width, height: b.height })), this.direction);
    boxes.forEach((box, i) => {
      box.position = pushed[i]!;
    });
    return boxes;
  }

  /** Tamaño del step con sus hijos ya colocados dentro (posición aún sin fijar). */
  measure(step: StepNodeDto): StepBox {
    const { stepWidth, stepHeight, collapsedHeight, containerMinWidth, headerHeight, padding, laneGap } = GRAPH_METRICS;
    const box: StepBox = { step, position: { x: 0, y: 0 }, basePosition: { x: 0, y: 0 }, width: stepWidth, height: stepHeight, collapsed: false, slots: [], children: [], lanes: [] };
    if (!isContainerStep(step, this.options.containerSpecs)) return box;

    box.slots = resolveSlots(step, this.options.containerSpecs);
    box.collapsed = this.collapsed.has(step.id);
    box.width = containerMinWidth;
    box.height = collapsedHeight;
    if (box.collapsed) return box;

    // Un único hueco sin calle solo si el step no declara más contenedores: un Switch con `cases: {}` y sin `default` tiene un solo
    // hueco (el `default` declarado) y aun así necesita su calle, o no se vería dónde soltar.
    const declared = Math.max(this.options.containerSpecs?.(step.type ?? IMPLICIT_GROUP_TAG)?.length ?? 0, Object.keys(step.containers ?? {}).length);
    const single = box.slots.length === 1 && box.slots[0]!.ref.key === undefined && declared <= 1;
    if (single || box.slots.length === 0) {
      const slot = box.slots[0];
      const origin = { x: padding, y: headerHeight + padding };
      box.children = slot ? this.placeSiblings(slot.steps, sequenceEdges(slot), origin) : [];
      const area = contentSize(box.children, origin);
      box.width = Math.max(containerMinWidth, area.right + padding);
      box.height = area.bottom + padding;
      return box;
    }

    let x = padding;
    let height = 0;
    for (const slot of box.slots) {
      const lane = this.measureLane(slot);
      lane.position = { x, y: headerHeight };
      x += lane.width + laneGap;
      height = Math.max(height, lane.height);
      box.lanes.push(lane);
    }
    box.width = Math.max(containerMinWidth, x - laneGap + padding);
    box.height = headerHeight + height + padding;
    return box;
  }

  private measureLane(slot: SlotLayout): LaneBox {
    const { laneHeaderHeight, padding } = GRAPH_METRICS;
    const origin = { x: padding, y: laneHeaderHeight + padding };
    const children = this.placeSiblings(slot.steps, sequenceEdges(slot), origin);
    const area = contentSize(children, origin);
    return { slot, position: { x: 0, y: 0 }, width: area.right + padding, height: area.bottom + padding, children };
  }
}

function sequenceEdges(slot: SlotLayout): [string, string][] {
  if (slot.execution === 'parallel') return [];
  return slot.steps.slice(1).map((step, i) => [slot.steps[i]!.id, step.id]);
}

/** Borde derecho e inferior del contenido; un hueco vacío reserva un área mínima para soltar steps. */
function contentSize(children: StepBox[], origin: XYPosition): { right: number; bottom: number } {
  if (children.length === 0) {
    return { right: origin.x + GRAPH_METRICS.emptySlotWidth, bottom: origin.y + GRAPH_METRICS.emptySlotHeight };
  }
  return {
    right: Math.max(...children.map((c) => c.position.x + c.width)),
    bottom: Math.max(...children.map((c) => c.position.y + c.height)),
  };
}

/** Secuencia del primer nivel como pares `[anterior, siguiente]`: el orden de la lista es el de ejecución. */
export function topLevelSequence(document: WorkflowDocumentDto): [string, string][] {
  return document.steps.slice(1).map((step, i): [string, string] => [document.steps[i]!.id, step.id]);
}

/** Lo que el layout lee de `WorkflowLayoutDto`: plegados, dirección y posiciones guardadas (relativas a su padre). */
export type LayoutInput = Partial<Pick<WorkflowLayoutDto, 'collapsed' | 'direction' | 'positions'>>;

/** Layout completo, calculado del documento y de `layout` (plegados, dirección y posiciones guardadas). */
export function layoutDocument(
  document: WorkflowDocumentDto,
  layout: LayoutInput | null,
  options: LayoutOptions = {},
): DocumentLayout {
  const builder = new LayoutBuilder(layout, options);
  return { steps: builder.placeSiblings(document.steps, topLevelSequence(document), { x: 0, y: 0 }, false) };
}

export function emptyLayout(): WorkflowLayoutDto {
  return { version: 1, positions: {} };
}
