import { describe, expect, it } from 'vitest';
import { abbreviatePath, folderName } from './pathText';

describe('abbreviatePath', () => {
  it('deja intacta una ruta que cabe', () => {
    expect(abbreviatePath('C:\\ws\\mio', 34)).toBe('C:\\ws\\mio');
  });

  it('conserva los últimos tramos y sustituye el inicio por «…»', () => {
    const text = abbreviatePath('C:\\Users\\yo\\WorkflowDesigner\\workspaces\\default', 24);
    expect(text).toBe('…\\workspaces\\default');
    expect(text.length).toBeLessThanOrEqual(24);
  });

  it('usa la barra de la ruta (Linux)', () => {
    expect(abbreviatePath('/home/yo/WorkflowDesigner/workspaces/default', 24)).toBe('…/workspaces/default');
  });

  it('nunca pierde el último tramo, por largo que sea', () => {
    expect(abbreviatePath('C:\\a\\una-carpeta-con-un-nombre-muy-largo-de-verdad', 10)).toBe('…\\una-carpeta-con-un-nombre-muy-largo-de-verdad');
  });
});

describe('folderName', () => {
  it('da el último tramo, con o sin barra final', () => {
    expect(folderName('C:\\a\\b\\mio')).toBe('mio');
    expect(folderName('/a/b/mio/')).toBe('mio');
  });
});
