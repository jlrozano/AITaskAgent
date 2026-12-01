import { Field } from '../../shared/ui';
import { StringListEditor } from './forms/StringListEditor';
import type { FileToolsModel } from './model/types';

export interface FileToolsFormProps {
  value: FileToolsModel;
  onChange: (patch: Partial<FileToolsModel>) => void;
}

/** FileTools: tools de lectura/escritura de ficheros acotadas a una carpeta raíz y a las que se añadan. */
export function FileToolsForm({ value, onChange }: FileToolsFormProps) {
  return (
    <fieldset>
      <legend>FileTools</legend>
      <label className="env-check">
        <input type="checkbox" checked={value.enabled} onChange={(e) => onChange({ enabled: e.target.checked })} /> Activado
      </label>
      <p className="ui-field__hint">
        Da al modelo tools para leer y escribir ficheros. Solo alcanzan la carpeta raíz y las adicionales; los «..» y los enlaces que salgan
        de ellas se rechazan.
      </p>
      {value.enabled && (
        <>
          <Field
            label="Carpeta raíz"
            hint="Vacío = la carpeta desde la que se ejecuta el servidor (o el CLI). Una ruta relativa se resuelve contra esa carpeta."
          >
            {(c) => <input {...c} value={value.rootDirectory} onChange={(e) => onChange({ rootDirectory: e.target.value })} />}
          </Field>
          <StringListEditor
            label="Carpetas adicionales"
            hint="Admiten ${VARIABLE} de entorno, por ejemplo ${HOME}/docs."
            items={value.additionalDirectories}
            onChange={(additionalDirectories) => onChange({ additionalDirectories })}
            placeholder="${HOME}/docs"
          />
        </>
      )}
    </fieldset>
  );
}
