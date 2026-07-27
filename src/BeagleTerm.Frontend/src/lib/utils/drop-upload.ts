import { isTransferEligible } from '$lib/utils/source';

const MAX_FILE_SIZE_BYTES = 100 * 1024 * 1024; // 100MB

export interface DropUploadFile {
  name: string;
  path: string;
  size: number;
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
  if (!isTransferEligible(sessionManagerId)) {
    return 'File upload is only available for remote sessions (SSH, WSL, or workspace)';
  }
  return null;
}

/**
 * Validate and extract files from a drop event's DataTransfer.
 * WebView2 (Photino) provides file.path on dropped files.
 */
export function validateDropFiles(dataTransfer: DataTransfer): DropValidation {
  const fileList = dataTransfer.files;
  if (!fileList || fileList.length === 0) {
    return { ok: false, error: 'No files dropped' };
  }

  const files: DropUploadFile[] = [];
  const errors: string[] = [];

  for (let i = 0; i < fileList.length; i++) {
    const file = fileList[i];

    // WebView2 provides path via file.path (Electron-style)
    const filePath = (file as any).path as string | undefined;
    if (!filePath) {
      errors.push(`${file.name}: file path not available (browser mode not supported)`);
      continue;
    }

    if (file.size > MAX_FILE_SIZE_BYTES) {
      const sizeMB = Math.round(file.size / (1024 * 1024));
      errors.push(`${file.name}: ${sizeMB}MB exceeds 100MB limit`);
      continue;
    }

    files.push({
      name: file.name,
      path: filePath,
      size: file.size,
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
 * Shows "Drop to upload to hostname:cwd" when info is available.
 */
export function getDropZoneLabel(hostname?: string, cwd?: string): string {
  if (hostname && cwd) {
    return `Drop to upload to ${hostname}:${cwd}`;
  }
  if (hostname) {
    return `Drop to upload to ${hostname}`;
  }
  return 'Drop to upload';
}
