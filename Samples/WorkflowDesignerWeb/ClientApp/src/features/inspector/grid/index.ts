// Rejilla de propiedades y rejilla de hooks del inspector, y su lógica pura de edición múltiple (src/domain/commonFields.ts).
export { PropertyGrid, resolveEditor, type GridEditors, type PropertyChange, type PropertyGridProps } from './PropertyGrid';
export { HooksGrid, type HookCodeDialogProps, type HooksGridChange, type HooksGridPatch, type HooksGridProps, type HooksGridValue } from './HooksGrid';
export {
  aggregateValues,
  categoryOf,
  changesFor,
  commonFields,
  commonSlots,
  editorValue,
  isModified,
  jsonEqual,
  normalizeSignature,
  revertChanges,
  sameSignature,
  type AggregateValue,
  type FieldCategory,
  type ValueChange,
} from '../../../domain/commonFields';
