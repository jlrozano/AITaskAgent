// Hooks y validadores que el inspector ofrece en «Hooks»: los del servidor (GET /api/hooks, §14.5) y, con un paquete abierto, también los de su
// unidad C# (GET /api/packages/{id}/hooks, §15.6: `csharp/shared.cs` con [Hook], [Validator] y [ResultValidator]). Se piden al montar, al
// abrir otro paquete y cuando el editor del C# compartido guarda (`refresh`). Sin proveedor, o si el servidor no los ofrece (uno antiguo), la
// lista queda vacía: el inspector sigue mostrando lo que el step ya tiene escrito. La misma respuesta del paquete trae las funciones JavaScript que
// se pueden usar como validador (`js:<librería>.<función>`, §18.7); sin paquete, o con la lista global, no hay ninguna.
import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import type { HookInfoDto, PackageHooksDto, ScriptFunctionDto, ValidationErrorDto } from '../api/types';
import { errorMessage, useApi } from './api';
import { usePackages } from './packages';

export interface HooksValue {
  hooks: HookInfoDto[];
  loading: boolean;
  error: string | null;
  /** Por qué faltan los hooks de la unidad C# del paquete (el fichero compartido no compila); vacío si compila o no hay unidad. */
  diagnostics: ValidationErrorDto[];
  /** Schemas que declara la unidad C# del paquete con `[ResponseType]` (se suman a los schemas del paquete en los selectores). */
  responseTypes: string[];
  /** Funciones JavaScript que un step puede nombrar como validador (`js:<librería>.<función>`, §18.7); vacía sin paquete o con un servidor antiguo. */
  scriptFunctions: ScriptFunctionDto[];
  /** Por qué una librería JS no ofrece ninguna función (una línea cada una). */
  scriptProblems: string[];
  /** Vuelve a pedirlos (tras guardar el C# compartido). */
  refresh: () => void;
}

const EMPTY: HooksValue = { hooks: [], loading: false, error: null, diagnostics: [], responseTypes: [], scriptFunctions: [], scriptProblems: [], refresh: () => undefined };
const HooksContext = createContext<HooksValue | null>(null);

export function HooksProvider({ children }: { children: ReactNode }) {
  const api = useApi();
  const { current } = usePackages();
  const packageId = current?.id ?? null;
  const editId = current?.editId ?? null;
  const [hooks, setHooks] = useState<HookInfoDto[]>([]);
  const [diagnostics, setDiagnostics] = useState<ValidationErrorDto[]>([]);
  const [responseTypes, setResponseTypes] = useState<string[]>([]);
  const [scriptFunctions, setScriptFunctions] = useState<ScriptFunctionDto[]>([]);
  const [scriptProblems, setScriptProblems] = useState<string[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [version, setVersion] = useState(0);

  useEffect(() => {
    let alive = true;
    const global = (): Promise<PackageHooksDto> => api.getHooks().then((list) => ({ hooks: list, diagnostics: [] }));
    const request = packageId ? api.getPackageHooks(packageId).catch(global) : global();
    request
      .then(
        (result) =>
          alive &&
          (setHooks(result.hooks),
          setDiagnostics(result.diagnostics),
          setResponseTypes(result.responseTypes ?? []),
          setScriptFunctions(result.scriptFunctions ?? []),
          setScriptProblems(result.scriptProblems ?? []),
          setError(null)),
      )
      .catch((e: unknown) => alive && setError(errorMessage(e)))
      .finally(() => alive && setLoading(false));
    return () => {
      alive = false;
    };
  }, [api, packageId, editId, version]);

  const refresh = useCallback(() => setVersion((v) => v + 1), []);
  const value = useMemo<HooksValue>(
    () => ({ hooks, loading, error, diagnostics, responseTypes, scriptFunctions, scriptProblems, refresh }),
    [hooks, loading, error, diagnostics, responseTypes, scriptFunctions, scriptProblems, refresh],
  );
  return <HooksContext.Provider value={value}>{children}</HooksContext.Provider>;
}

/** A diferencia de las demás, no exige proveedor: sin él no hay hooks que ofrecer (los tests aislados del inspector no lo montan). */
export function useHooks(): HooksValue {
  return useContext(HooksContext) ?? EMPTY;
}
