// Following an upload's background extraction, shared by the upload wizard and Add Splits.

import { authHeaders, readError } from '@/services/api';

const POLL_INTERVAL_MS = 1500;
const MAX_POLL_FAILURES = 5;

// Share of the bar given to each phase: uploading the file, waiting for the LLM's first rows,
// then extracting rows. The last 5% is left for the results arriving.
const UPLOAD_END = 8;
const START_END = 15;
const EXTRACT_END = 95;

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** Bar percentage for the current phase (see the *_END constants). */
export function progressPercent({ phase, uploadFraction, rows, expectedRows, extractingSeconds }) {
  switch (phase) {
    case 'uploading':
      return UPLOAD_END * uploadFraction;
    case 'queued':
      return UPLOAD_END;
    case 'extracting': {
      if (rows === 0) {
        // The model reads the whole file before writing its first row; ease toward START_END.
        return UPLOAD_END + (START_END - UPLOAD_END) * (1 - Math.exp(-extractingSeconds / 15));
      }
      // Without an estimate, approach the end asymptotically instead of claiming a fraction.
      const fraction = expectedRows ? Math.min(rows / expectedRows, 1) : 1 - Math.exp(-rows / 250);
      return START_END + (EXTRACT_END - START_END) * fraction;
    }
    case 'done':
      return 100;
    default:
      return 0;
  }
}

export function formatElapsed(seconds) {
  const m = Math.floor(seconds / 60);
  const s = String(Math.floor(seconds % 60)).padStart(2, '0');
  return `${m}:${s}`;
}

export function progressLabel({ phase, uploadFraction, rows, expectedRows }) {
  switch (phase) {
    case 'uploading':
      return `Uploading file… ${Math.round(uploadFraction * 100)}%`;
    case 'queued':
      return 'Waiting for another upload to finish extracting…';
    case 'extracting':
      if (rows === 0) return 'AI is reading the file…';
      if (expectedRows && rows >= expectedRows) return `Extracted ${rows} results — finishing up…`;
      return expectedRows
        ? `Extracted ${rows} of ~${expectedRows} results…`
        : `Extracted ${rows} results…`;
    case 'done':
      return `Done — extracted ${rows} results`;
    default:
      return '';
  }
}

/**
 * Polls GET /api/results/upload/{id} until the server has read the file, reporting progress as
 * { phase, rows, expectedRows }. Resolves with the final status, or null once `isCancelled()`.
 */
export async function pollUntilExtracted(batchId, { isCancelled, onProgress }) {
  let failures = 0;
  while (!isCancelled()) {
    await sleep(POLL_INTERVAL_MS);
    if (isCancelled()) break;

    let status;
    try {
      const res = await fetch(`/api/results/upload/${batchId}`, { headers: authHeaders() });
      if (!res.ok) {
        // A 4xx is a real answer (e.g. the batch was deleted); retry only server/network blips.
        const error = new Error(await readError(res));
        if (res.status < 500) error.fatal = true;
        throw error;
      }
      status = await res.json();
      failures = 0;
    } catch (err) {
      if (err.fatal || ++failures >= MAX_POLL_FAILURES) throw err;
      continue;
    }

    switch (status.state) {
      case 'Ready':
        return status;
      case 'Failed':
        throw new Error(`Extraction failed: ${status.error || 'unknown error'}`);
      case 'Extracting':
        onProgress({ phase: 'extracting', rows: status.rowsExtracted, expectedRows: status.expectedRows });
        break;
      default: // Queued
        onProgress({ phase: 'queued' });
    }
  }
  return null;
}
