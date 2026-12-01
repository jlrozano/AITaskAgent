// YAML de solo lectura con resaltado ligero. Se pinta línea a línea, memorizado por texto.
import { memo, useMemo } from 'react';
import { tokenizeYamlLine } from './yamlHighlight';

const Line = memo(function Line({ text }: { text: string }) {
  return (
    <>
      {tokenizeYamlLine(text).map((token, i) => (
        <span key={i} className={`wf-yaml__${token.kind}`}>
          {token.text}
        </span>
      ))}
      {'\n'}
    </>
  );
});

export function YamlView({ yaml }: { yaml: string }) {
  const lines = useMemo(() => yaml.replace(/\n$/, '').split('\n'), [yaml]);
  return (
    <pre className="wf-yaml" aria-label="YAML del workflow" tabIndex={0}>
      <code>
        {lines.map((line, i) => (
          <Line key={i} text={line} />
        ))}
      </code>
    </pre>
  );
}
