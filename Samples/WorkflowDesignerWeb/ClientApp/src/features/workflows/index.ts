// Única entrada pública de la feature. Lo demás de esta carpeta es privado.
import { lazy } from 'react';
export { ValidationIndicator } from './ValidationIndicator';

// YamlPreview arrastra el resaltado y el diálogo de importación: se descarga al abrir la pestaña YAML. Quien lo
// monte debe envolverlo en <Suspense>.
export const YamlPreview = lazy(() => import('./YamlPreview').then((m) => ({ default: m.YamlPreview })));
