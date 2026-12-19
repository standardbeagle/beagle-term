import { isUploadEligible } from '$lib/utils/source';

/**
 * Cap for a single dropped FILE on the legacy single-file path (`transfer:upload`, which reads
 * the whole file into one `file.write`). `transfer:uploadTree` streams, so a tree drop is not
 * capped here; the per-host transport moves it in whatever way scales.
 */
const MAX_FILE_SIZE_BYTES = 100 * 1024 * 1024; // 100MB

export interface DropUploadFile {
  name: string;
  path: string;
  size: number;
  /** A dropped folder. Its size is meaningless (0); the host walks it. */
  isDirectory: boolean;
}

export interface DropUploadResult {
  ok: true;
  files: DropUploadFile[];
}

export interface DropUploadError {
  ok: false;
  error: string;
}

export type DropValidation = DropUploadResult | DropUploadError;

/**
 * Check whether file drop upload is allowed for the given session manager.
 * Returns an error message if not eligible, or null if eligible.
 */
export function getDropEligibilityError(sessionManagerId?: string): string | null {
  if (!sessionManagerId) {
    return 'No active session';
  }
  if (!isUploadEligible(sessionManagerId)) {
    return 'File upload needs a connected session';
  }
  return null;
}

/**
 * Validate and extract files from a drop event's DataTransfer.
 * WebView2 (Photino) provides file.path on dropped files — folders included: a dropped folder
 * arrives as a `File` of size 0 whose `path` is the folder, and the matching
 * `DataTransferItem.webkitGetAsEntry()` says it is a directory. The host walks the folder;
 * nothing here enumerates it (a browser cannot give real paths for the children anyway).
 *
 * `enforceSizeLimit` is for the legacy single-file upload; a tree upload streams and is
 * not capped client-side.
 */
export function validateDropFiles(
  dataTransfer: DataTransfer,
  options: { enforceSizeLimit?: boolean } = {}
): DropValidation {
  const fileList = dataTransfer.files;
  if (!fileList || fileList.length === 0) {
    return { ok: false, error: 'No files dropped' };
  }
  const enforceSizeLimit = options.enforceSizeLimit ?? true;

  const files: DropUploadFile[] = [];
  const errors: string[] = [];

  for (let i = 0; i < fileList.length; i++) {
    const file = fileList[i];
    const entry = dataTransfer.items?.[i]?.webkitGetAsEntry?.() ?? null;
    const isDirectory = !!entry?.isDirectory;

    // WebView2 provides path via file.path (Electron-style)
    const filePath = (file as any).path as string | undefined;
    if (!filePath) {
      errors.push(`${file.name}: file path not available (browser mode not supported)`);
      continue;
    }

    if (!isDirectory && enforceSizeLimit && file.size > MAX_FILE_SIZE_BYTES) {
      const sizeMB = Math.round(file.size / (1024 * 1024));
      errors.push(`${file.name}: ${sizeMB}MB exceeds 100MB limit`);
      continue;
    }

    files.push({
      name: file.name,
      path: filePath,
      size: isDirectory ? 0 : file.size,
      isDirectory,
    });
  }

  if (errors.length > 0) {
    return { ok: false, error: errors.join('\n') };
  }

  if (files.length === 0) {
    return { ok: false, error: 'No valid files to upload' };
  }

  return { ok: true, files };
}

/**
 * Build a display label for the drop zone overlay.
 * Shows "Drop to attach on hostname — folders copy to cwd" when info is available.
 */
export function getDropZoneLabel(hostname?: string, cwd?: string): string {
  // Files are attached (their paths go at the prompt); a folder is copied into the working directory.
  if (hostname && cwd) {
    return `Drop to attach on ${hostname} — folders copy to ${cwd}`;
  }
  if (hostname) {
    return `Drop to attach on ${hostname}`;
  }
  return 'Drop to attach';
}
