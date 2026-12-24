/**
 * useLinkParams - reads the query parameters of an emailed link (password reset, email
 * confirmation), then removes them from the address bar so the token in them doesn't stay in the
 * browser history or reach anything else that reads the page's address.
 */

import { useEffect, useState } from 'react';
import { useNavigate, useSearchParams } from 'react-router-dom';

/** @returns {URLSearchParams} the parameters the page was opened with */
export function useLinkParams() {
  const [searchParams] = useSearchParams();
  const [linkParams] = useState(searchParams);
  const navigate = useNavigate();
  const hasParams = searchParams.size > 0;

  useEffect(() => {
    if (hasParams) navigate({ search: '' }, { replace: true });
  }, [hasParams, navigate]);

  return linkParams;
}
