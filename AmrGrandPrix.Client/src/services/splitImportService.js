/**
 * Adding split times to results that are already saved, by reading their file again.
 */

import * as tokenService from './tokenService';
import { authHeaders, request } from './api';

/** Starts reading `file`, or the text kept from the original upload. Returns { uploadBatchId }. */
export const startSplitImport = (batchId, file) => {
  const body = new FormData();
  // The endpoint only accepts a form, and an empty one isn't valid
  if (file) body.append('file', file);
  else body.append('useStoredText', 'true');
  return request(`/api/results/batch/${batchId}/splits`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${tokenService.getAccessToken()}` },
    body,
  });
};

/** { fileName, raceName, year, races: [{ raceId, rows, courseSplits, ... }], unmatched } */
export const getSplitImport = (batchId) => request(`/api/results/splits/${batchId}`, { headers: authHeaders() });

/** `races`: [{ raceId, splitColumns, rows: [{ resultId, splits }] }]. Returns { resultsUpdated }. */
export const saveSplitImport = (batchId, races) =>
  request(`/api/results/splits/${batchId}`, {
    method: 'POST',
    headers: authHeaders(),
    body: JSON.stringify({ races }),
  });
