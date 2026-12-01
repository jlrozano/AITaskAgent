// El step que aporta un plugin lleva la insignia «Plugin» con el id como tooltip (§25.9); los del motor y del host no llevan nada.
import { render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import type { StepTypeDto } from '../../api/types';
import { PaletteItem } from './PaletteItem';

const step = (extra: Partial<StepTypeDto> = {}): StepTypeDto => ({
  tag: 'AcmeEcho',
  description: 'Devuelve el texto.',
  category: 'other',
  parameters: { type: 'object' },
  containers: [],
  structural: [],
  ...extra,
});

describe('PaletteItem y plugins', () => {
  it('marca el step de un plugin con la insignia y el id de tooltip, sea de NuGet o de carpeta', () => {
    const { rerender } = render(
      <ul>
        <PaletteItem step={step({ plugin: { id: 'Acme.Steps', version: '1.2.0', origin: 'nuget' } })} onAdd={vi.fn()} />
      </ul>,
    );
    expect(screen.getByText('Plugin')).toHaveAttribute('title', 'Acme.Steps');
    rerender(
      <ul>
        <PaletteItem step={step({ plugin: { id: 'CodebaseAnalysis', version: '1.0.0', origin: 'folder' } })} onAdd={vi.fn()} />
      </ul>,
    );
    expect(screen.getByText('Plugin')).toHaveAttribute('title', 'CodebaseAnalysis');
  });

  it('un step integrado no lleva insignia ni menciona extensiones ni NuGet', () => {
    render(
      <ul>
        <PaletteItem step={step()} onAdd={vi.fn()} />
      </ul>,
    );
    expect(screen.queryByText('Plugin')).not.toBeInTheDocument();
    expect(screen.queryByText('NuGet')).not.toBeInTheDocument();
    expect(screen.queryByText(/extensión/i)).not.toBeInTheDocument();
  });
});
