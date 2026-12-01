import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import type { ToolDto } from '../../../api/types';
import { ToolQualifiedName } from './ToolsField';

const tool = (patch: Partial<ToolDto>): ToolDto => ({ name: 'view_file', description: '', source: 'Plugin:Acme', parameters: {}, ...patch });

describe('ToolQualifiedName', () => {
  it('enseña el nombre cualificado de una tool que gana su nombre', () => {
    render(<ToolQualifiedName tool={tool({ qualifiedName: 'Plugin:Acme:view_file' })} />);
    expect(screen.getByText('Plugin:Acme:view_file')).toBeInTheDocument();
  });

  it('explica por qué una tool tapada solo se pide por su nombre cualificado', () => {
    render(<ToolQualifiedName tool={tool({ name: 'FileTools:view_file', source: 'FileTools', qualifiedName: 'FileTools:view_file' })} />);
    expect(screen.getByText(/mismo nombre/)).toBeInTheDocument();
  });

  it('no pinta nada con un servidor antiguo que no manda el nombre cualificado', () => {
    const { container } = render(<ToolQualifiedName tool={tool({})} />);
    expect(container).toBeEmptyDOMElement();
  });
});
