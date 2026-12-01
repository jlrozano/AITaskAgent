import { describe, expect, it } from 'vitest';
import { describeError, mergeValidationErrors } from './workflowNames';

describe('errores', () => {
  it('une sin duplicar por step y mensaje', () => {
    const merged = mergeValidationErrors([{ message: 'm', stepId: 's' }], [{ message: 'm', stepId: 's' }, { message: 'otro' }]);
    expect(merged).toHaveLength(2);
  });
  it('describe con línea y columna', () => {
    expect(describeError({ message: 'x', line: 3, column: 5 })).toBe('Línea 3, columna 5: x');
    expect(describeError({ message: 'x', line: 3 })).toBe('Línea 3: x');
    expect(describeError({ message: 'x' })).toBe('x');
  });
});
