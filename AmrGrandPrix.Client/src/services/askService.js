/**
 * Ask Service
 * Natural-language search over race results and Grand Prix standings (signed-in users only).
 */

import { authHeaders, readError } from './api';

/**
 * { answer, searches: [{ filters: [text], ageGroupsMayBeIncomplete, headToHead,
 *   groups: [{ label, totalResults, totalRunners, rows: [{ raceId, runnerId, runnerName, raceName, year,
 *     gender, ageCategory, status, time, place, placeGender, isCourseRecord }] }] }],
 *   standings: [{ filters: [text], tentativeYears: [year],
 *     groups: [{ label, totalStandings, rows: [{ runnerId, runnerName, year, gender, ageCategory, rank,
 *       totalPoints, races: [{ raceId, raceName, points, counted, isRecordBonus }] }] }] }] }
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
