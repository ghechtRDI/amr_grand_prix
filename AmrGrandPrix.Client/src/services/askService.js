/**
 * Ask Service
 * Natural-language search over race results (signed-in users only).
 */

import { authHeaders, readError } from './api';

/**
 * { answer, searches: [{ filters: [text], ageGroupsMayBeIncomplete,
 *   groups: [{ label, totalResults, totalRunners, rows: [{ raceId, runnerId, runnerName, raceName, year,
 *     gender, ageCategory, status, time, place, placeGender, isCourseRecord }] }] }] }
 */
export const askQuestion = async (question) => {
  const response = await fetch('/api/ask', {
    method: 'POST',
    headers: authHeaders(),
    body: JSON.stringify({ question }),
  });
  if (response.status === 429) throw new Error("You've reached today's question limit. Please try again tomorrow.");
  if (!response.ok) throw new Error(await readError(response));
  return response.json();
};
