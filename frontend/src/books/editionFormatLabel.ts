import type { EditionFormat } from '../api/generated/types.gen';

export function editionFormatLabel(format: EditionFormat | null | undefined) {
  return format === 'Print' ? undefined : format ?? undefined;
}