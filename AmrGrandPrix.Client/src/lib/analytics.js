/**
 * Google Analytics 4.
 *
 * Loads only when VITE_GA_MEASUREMENT_ID is set at build time (production; unset in dev and the
 * sandbox), and only for visitors who aren't Admins/Managers, so volunteers uploading results don't
 * skew the numbers. Page views are sent by components/layout/RouteTracker.jsx, never automatically.
 *
 * Privacy: Google signals and ad personalization are off, and events never carry names or search
 * text. URLs are sent without their query string, except for the parameters in ALLOWED_PARAMS:
 * emailed links carry sign-in tokens there. See pages/Privacy.jsx, which must stay in step with
 * what is sent here.
 */

const MEASUREMENT_ID = import.meta.env.VITE_GA_MEASUREMENT_ID;

export const analyticsEnabled = !!MEASUREMENT_ID;

let loaded = false;
let internalTraffic = false;

/**
 * Never tracked, whoever is viewing them: admin pages, and the pages emailed links open. gtag.js
 * isn't even loaded on those, because it reads the address bar for the events it sends itself.
 */
const isExcludedPath = (pathname) => /^\/(admin|reset-password|confirm-email)(\/|$)/i.test(pathname);

/** Query parameters that say something useful and can't hold personal data. */
const ALLOWED_PARAMS = /^(tab|year|utm_(source|medium|campaign|term|content))$/;

/** The page's address without its fragment or any query parameter not known to be safe. */
function safeUrl(url) {
  const safe = new URL(url.pathname, url.origin);
  for (const [key, value] of url.searchParams) {
    if (ALLOWED_PARAMS.test(key)) safe.searchParams.append(key, value);
  }
  return safe.href;
}

/** Injects gtag.js once. A no-op without a measurement ID or on an excluded page. */
export function initAnalytics() {
  if (!MEASUREMENT_ID || loaded || isExcludedPath(window.location.pathname)) return;
  loaded = true;

  window.dataLayer = window.dataLayer || [];
  window.gtag = function gtag() {
    // gtag.js expects the arguments object itself, not an array
    window.dataLayer.push(arguments);
  };
  window.gtag('js', new Date());
  window.gtag('config', MEASUREMENT_ID, {
    send_page_view: false,
    page_location: safeUrl(new URL(window.location.href)),
    allow_google_signals: false,
    allow_ad_personalization_signals: false,
  });

  const script = document.createElement('script');
  script.async = true;
  script.src = `https://www.googletagmanager.com/gtag/js?id=${encodeURIComponent(MEASUREMENT_ID)}`;
  document.head.appendChild(script);
}

/** Set while an Admin/Manager is signed in; nothing is sent meanwhile. */
export function setInternalTraffic(isInternal) {
  internalTraffic = isInternal;
}

function canSend(pathname = window.location.pathname) {
  return loaded && !internalTraffic && !isExcludedPath(pathname);
}

/**
 * A page view. Pass the URL captured when the page was shown: by the time a delayed page view
 * is sent, the browser may already be on the next page.
 * @param {URL} url
 * @param {string} title
 */
export function trackPageView(url, title) {
  if (!canSend(url.pathname)) return;
  const pageLocation = safeUrl(url);
  // Also for the events gtag.js sends by itself (scrolls, engagement), which use the full address
  window.gtag('set', { page_location: pageLocation });
  window.gtag('event', 'page_view', {
    page_location: pageLocation,
    page_title: title,
  });
}

/**
 * A custom event. Keep params free of personal data: no names, emails, or search text.
 * @param {string} name snake_case event name, e.g. "standings_view_change"
 * @param {Record<string, string | number>} [params]
 */
export function trackEvent(name, params = {}) {
  if (!canSend()) return;
  window.gtag('event', name, params);
}
