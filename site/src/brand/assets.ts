// URLs of the brand files named in brand.mjs, resolved through Vite (fingerprinted into the build), so a page
// asks for `brandUrl('logo')` and never spells a path into assets/icon/.
import { brand } from './brand.mjs';

const files = import.meta.glob('../../../assets/icon/*.{svg,png}', {
  query: '?url',
  import: 'default',
  eager: true,
}) as Record<string, string>;

export function brandUrl(key: keyof typeof brand.assets): string {
  // brand.assets paths are relative to the site root, which is ../../ from this file.
  const url = files[`../../${brand.assets[key]}`];
  if (!url) throw new Error(`brand asset "${key}" (${brand.assets[key]}) not found under assets/icon/`);
  return url;
}
