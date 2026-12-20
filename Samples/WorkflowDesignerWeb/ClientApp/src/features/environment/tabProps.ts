import type { EnvIssue } from './model/environmentValidation';
import type { EnvModel } from './model/types';

/** Props comunes de los editores de proveedores y perfiles. */
export interface EnvTabProps {
  model: EnvModel;
  update: (change: (model: EnvModel) => EnvModel) => void;
  issues: EnvIssue[];
  /** Hay cambios sin guardar en la configuración (las consultas al servidor usan lo guardado). */
  dirty?: boolean;
}
