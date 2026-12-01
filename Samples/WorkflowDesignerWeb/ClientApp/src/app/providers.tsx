// Composición de proveedores (Workspace justo bajo Api: al abrir otro workspace todo lo de dentro se vuelve a montar; TemplateUi arriba del resto: lo usan las listas y los orígenes). El orden importa: cada uno usa los de fuera (Workflow necesita Catalog; Packages necesita
// Workflow y Secrets (423 al guardar); Plugins necesita Catalog y Validation (refresca el catálogo y revalida); Environment, Tools y Run necesitan Packages, que es el paquete abierto; todos necesitan Api).
import type { ReactNode } from 'react';
import type { WorkflowApi } from '../api/client';
import { ThemeProvider } from '../shared/theme';
import { ToastProvider } from '../shared/ui';
import {
  ApiProvider,
  CatalogProvider,
  EnvironmentProvider,
  HooksProvider,
  PackagesProvider,
  PluginsProvider,
  RunProvider,
  ScriptsProvider,
  SecretsProvider,
  TemplateOriginsProvider,
  TemplateUiProvider,
  ToolsProvider,
  ValidationProvider,
  WorkflowProvider,
  WorkspaceProvider,
} from '../state';

export function AppProviders({ api, children }: { api: WorkflowApi; children: ReactNode }) {
  return (
    <ThemeProvider>
      <ToastProvider>
        <ApiProvider api={api}>
          <WorkspaceProvider>
            <TemplateUiProvider>
              <SecretsProvider>
                <CatalogProvider>
                  <WorkflowProvider>
                    <PackagesProvider>
                      <ValidationProvider>
                        <PluginsProvider>
                          <TemplateOriginsProvider>
                            <EnvironmentProvider>
                              <ToolsProvider>
                                <HooksProvider>
                                  <ScriptsProvider>
                                    <RunProvider>{children}</RunProvider>
                                  </ScriptsProvider>
                                </HooksProvider>
                              </ToolsProvider>
                            </EnvironmentProvider>
                          </TemplateOriginsProvider>
                        </PluginsProvider>
                      </ValidationProvider>
                    </PackagesProvider>
                  </WorkflowProvider>
                </CatalogProvider>
              </SecretsProvider>
            </TemplateUiProvider>
          </WorkspaceProvider>
        </ApiProvider>
      </ToastProvider>
    </ThemeProvider>
  );
}
