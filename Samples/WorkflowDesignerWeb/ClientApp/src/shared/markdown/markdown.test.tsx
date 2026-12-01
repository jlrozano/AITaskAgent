// Visor de la ayuda: el Markdown que usan WorkflowDesigner.Core/Help/*.md, y que nada de él se convierte en HTML o en un enlace peligroso.
import { render, screen, within } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import MarkdownView from './MarkdownView';
import { parseInline, parseMarkdown, safeHref } from './markdown';

describe('parseMarkdown', () => {
  it('títulos, párrafos, listas anidadas, código con lenguaje, citas, tablas y regla', () => {
    const blocks = parseMarkdown(
      [
        '# Título',
        '',
        'Un párrafo',
        'en dos líneas.',
        '',
        '- uno',
        '  - dentro',
        '- dos',
        '',
        '1. primero',
        '2. segundo',
        '',
        '```csharp',
        'var x = 1;',
        '```',
        '',
        '> cita',
        '',
        '| A | B |',
        '|:--|--:|',
        '| `a` | b \\| c |',
        '',
        '---',
      ].join('\n'),
    );
    expect(blocks.map((b) => b.t)).toEqual(['h', 'p', 'list', 'list', 'code', 'quote', 'table', 'hr']);
    const list = blocks[2] as Extract<(typeof blocks)[number], { t: 'list' }>;
    expect(list.items).toHaveLength(2);
    expect(list.items[0]!.map((b) => b.t)).toEqual(['p', 'list']);
    expect(blocks[4]).toEqual({ t: 'code', lang: 'csharp', v: 'var x = 1;' });
    const table = blocks[6] as Extract<(typeof blocks)[number], { t: 'table' }>;
    expect(table.align).toEqual(['left', 'right']);
    expect(table.rows[0]![1]).toEqual([{ t: 'text', v: 'b | c' }]);
  });

  it('en línea: código, negrita, cursiva sin romper snake_case, enlaces y escapes', () => {
    expect(parseInline('`a*b` **negrita** *cursiva* mi_var_x \\*no\\*')).toEqual([
      { t: 'code', v: 'a*b' },
      { t: 'text', v: ' ' },
      { t: 'strong', c: [{ t: 'text', v: 'negrita' }] },
      { t: 'text', v: ' ' },
      { t: 'em', c: [{ t: 'text', v: 'cursiva' }] },
      { t: 'text', v: ' mi_var_x *no*' },
    ]);
    expect(parseInline('[guía](https://example.org/g)')).toEqual([{ t: 'link', href: 'https://example.org/g', c: [{ t: 'text', v: 'guía' }] }]);
  });

  it('solo son enlaces http(s), mailto y anclas', () => {
    expect(safeHref('https://a.b/c')).toBe('https://a.b/c');
    expect(safeHref('mailto:x@y.z')).toBe('mailto:x@y.z');
    expect(safeHref('#parametros')).toBe('#parametros');
    expect(safeHref('javascript:alert(1)')).toBeNull();
    expect(safeHref('JAVASCRIPT:alert(1)')).toBeNull();
    expect(safeHref('data:text/html,<b>x</b>')).toBeNull();
    expect(safeHref('vbscript:x')).toBeNull();
    expect(safeHref('//evil.example')).toBeNull();
  });
});

describe('MarkdownView', () => {
  it('pinta la estructura con elementos accesibles (los títulos bajan dos niveles dentro del diálogo)', () => {
    render(<MarkdownView aria-label="Ayuda" markdown={'# postProcess\n\n## Parámetros\n\n| Miembro | Acceso |\n|---|---|\n| `Result` | **escritura** |\n\n- uno\n- dos\n\n```js\nexports.f = 1;\n```'} />);
    expect(screen.getByRole('heading', { level: 3, name: 'postProcess' })).toBeInTheDocument();
    expect(screen.getByRole('heading', { level: 4, name: 'Parámetros' })).toBeInTheDocument();
    const table = screen.getByRole('table');
    expect(within(table).getByRole('columnheader', { name: 'Miembro' })).toBeInTheDocument();
    expect(within(table).getByText('escritura').tagName).toBe('STRONG');
    expect(screen.getAllByRole('listitem')).toHaveLength(2);
    expect(screen.getByText('exports.f = 1;').closest('pre')).toHaveAttribute('data-language', 'js');
  });

  it('el HTML del texto se queda en texto y un enlace inseguro no es un enlace', () => {
    const { container } = render(
      <MarkdownView markdown={'<script>alert(1)</script> <img src=x onerror=alert(1)>\n\n[mal](javascript:alert(1)) [bien](https://example.org)'} />,
    );
    expect(container.querySelector('script')).toBeNull();
    expect(container.querySelector('img')).toBeNull();
    expect(screen.getByText(/<script>alert\(1\)<\/script>/)).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'mal' })).toBeNull();
    expect(screen.getByText('mal').tagName).toBe('SPAN');
    const ok = screen.getByRole('link', { name: 'bien' });
    expect(ok).toHaveAttribute('href', 'https://example.org');
    expect(ok).toHaveAttribute('rel', 'noopener noreferrer');
    expect(ok).toHaveAttribute('target', '_blank');
  });
});
