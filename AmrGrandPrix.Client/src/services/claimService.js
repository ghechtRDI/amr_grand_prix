/**
 * Claim Service
 * Linking a user account to a runner record ("claim your results"). Users submit claims; an
 * Admin approves or rejects each one.
 */

import { authHeaders, request } from './api';

const URL = '/api/runner-claims';

/** RunnerMatchDto[]: runners that closely match the signed-in user's profile. */
export const getSuggestedMatches = () => request(`${URL}/suggested-matches`, { headers: authHeaders() });

/** The user's claim waiting for review ({ claimId, runnerId, runnerName, status, requestedAt }), or null. */
export const getPendingClaim = () => request(`${URL}/pending`, { headers: authHeaders() });

export const submitClaim = (runnerId) =>
  request(URL, { method: 'POST', headers: authHeaders(), body: JSON.stringify({ runnerId }) });

/** Admin only. RunnerClaimDto[] waiting for review. */
export const getClaimsToReview = () => request(`${URL}?status=Pending`, { headers: authHeaders() });

/** Admin only. Pass the claim as loaded: approval fails if the user's profile changed since. */
export const approveClaim = (claim) =>
  request(`${URL}/${claim.claimId}/approve`, {
    method: 'POST',
    headers: authHeaders(),
    body: JSON.stringify({ profileVersion: claim.profileVersion }),
  });

/** Admin only. */
export const rejectClaim = (claim) =>
  request(`${URL}/${claim.claimId}/reject`, { method: 'POST', headers: authHeaders(), body: JSON.stringify({}) });
