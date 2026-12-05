import { describe, it, expect } from 'vitest';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';

/**
 * Vitest reads `reporters.length` while resolving its config, so assigning the key an explicit
 * `undefined` aborts every run with a startup TypeError. CI sets GITHUB_ACTIONS and takes the
 * other branch of that ternary, so a regression would only ever show up on a developer machine.
 */
const code = readFileSync(join(__dirname, '..', '..', '..', 'vitest.config.ts'), 'utf8').replace(/\/\/[^\n]*/g, '');

describe('vitest reporter configuration', () => {
  it('adds the reporters key only on GitHub Actions instead of assigning a ternary', () => {
    expect(code).toContain("...(process.env.GITHUB_ACTIONS === 'true'");
    expect(code).not.toMatch(/reporters:\s*process\.env/);
  });
});
