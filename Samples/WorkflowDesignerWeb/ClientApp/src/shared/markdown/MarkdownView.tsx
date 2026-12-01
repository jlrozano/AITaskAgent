// Pinta el Markdown de ./markdown.ts con elementos de React (nunca `dangerouslySetInnerHTML`): el texto se escapa siempre y los enlaces
// inseguros se quedan en texto. Se carga perezosamente (import dinámico desde features/inspector/HookHelp.tsx): el resto de la aplicación
// no paga su tamaño.
import { Fragment, type ReactNode } from 'react';
import { parseMarkdown, type Block, type Inline } from './markdown';
import './markdown.css';

function inline(nodes: Inline[]): ReactNode[] {
  return nodes.map((n, i) => {
    switch (n.t) {
      case 'text':
        return <Fragment key={i}>{n.v}</Fragment>;
      case 'code':
        return <code key={i}>{n.v}</code>;
      case 'strong':
        return <strong key={i}>{inline(n.c)}</strong>;
      case 'em':
        return <em key={i}>{inline(n.c)}</em>;
      case 'link':
        return n.href ? (
          <a key={i} href={n.href} target={n.href.startsWith('#') ? undefined : '_blank'} rel="noopener noreferrer">
            {inline(n.c)}
          </a>
        ) : (
          <span key={i} className="markdown__unsafe-link">
            {inline(n.c)}
          </span>
        );
    }
  });
}

/** Los títulos bajan dos niveles: la ayuda vive dentro de un diálogo cuyo título ya es el de nivel superior. */
function Heading({ level, children }: { level: number; children: ReactNode }) {
  const tag = Math.min(level + 2, 6);
  if (tag === 3) return <h3>{children}</h3>;
  if (tag === 4) return <h4>{children}</h4>;
  if (tag === 5) return <h5>{children}</h5>;
  return <h6>{children}</h6>;
}

function blocks(list: Block[]): ReactNode[] {
  return list.map((b, i) => {
    switch (b.t) {
      case 'h':
        return (
          <Heading key={i} level={b.level}>
            {inline(b.c)}
          </Heading>
        );
      case 'p':
        return <p key={i}>{inline(b.c)}</p>;
      case 'hr':
        return <hr key={i} />;
      case 'code':
        return (
          <pre key={i} className="markdown__code" data-language={b.lang || undefined}>
            <code>{b.v}</code>
          </pre>
        );
      case 'quote':
        return <blockquote key={i}>{blocks(b.c)}</blockquote>;
      case 'list': {
        const items = b.items.map((item, k) => <li key={k}>{item.length === 1 && item[0]!.t === 'p' ? inline(item[0]!.c) : blocks(item)}</li>);
        return b.ordered ? (
          <ol key={i} start={b.start === 1 ? undefined : b.start}>
            {items}
          </ol>
        ) : (
          <ul key={i}>{items}</ul>
        );
      }
      case 'table':
        return (
          <div key={i} className="markdown__table">
            <table>
              <thead>
                <tr>
                  {b.head.map((cell, k) => (
                    <th key={k} style={b.align[k] ? { textAlign: b.align[k]! } : undefined}>
                      {inline(cell)}
                    </th>
                  ))}
                </tr>
              </thead>
              <tbody>
                {b.rows.map((row, r) => (
                  <tr key={r}>
                    {row.map((cell, k) => (
                      <td key={k} style={b.align[k] ? { textAlign: b.align[k]! } : undefined}>
                        {inline(cell)}
                      </td>
                    ))}
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        );
    }
  });
}

export interface MarkdownViewProps {
  markdown: string;
  className?: string;
  'aria-label'?: string;
}

export default function MarkdownView({ markdown, className, ...aria }: MarkdownViewProps) {
  return (
    <div className={['markdown', className].filter(Boolean).join(' ')} aria-label={aria['aria-label']}>
      {blocks(parseMarkdown(markdown))}
    </div>
  );
}
