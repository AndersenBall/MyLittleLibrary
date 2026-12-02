import type { EditionFormat } from '../api/generated/types.gen';

export function editionFormatLabel(format: EditionFormat) {
  return format === 'Print' ? undefined : format;
}