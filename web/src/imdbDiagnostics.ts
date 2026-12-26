/** * What each IMDb list outcome means to an operator, and what they can do about it. The codes * are the server's stable diagnostic codes; none names a list, a profile or an address. */ export const imdbDiagnostics: Record<
  string,
  string
> = {
  'imdb-watchlist-unavailable':
    'IMDb could not be reached or answered with an error. Movies that need the watchlist stay undecided; try again later.',
  'imdb-watchlist-access-challenge':
    'IMDb answered with a bot challenge instead of the list. FlexGet.NET does not solve challenges, so movies that need the watchlist stay undecided. Further requests wait as long as IMDb asks (5 minutes if it does not say, at most 24 hours).',
  'imdb-watchlist-captcha':
    'IMDb asked for a CAPTCHA instead of the list. It is not solved automatically, so movies that need the watchlist stay undecided. Further requests wait as long as IMDb asks (5 minutes if it does not say, at most 24 hours).',
  'imdb-watchlist-forbidden':
    'IMDb refused access to the list. Check that the list is public; further requests wait as long as IMDb asks (5 minutes if it does not say, at most 24 hours).',
  'imdb-watchlist-not-found':
    'IMDb has no public list at this address. Check the user ID or list ID, and that the list is public.',
  'imdb-watchlist-rate-limited':
    'IMDb asked to slow down. Further requests wait as long as IMDb asks (1 minute if it does not say, at most 24 hours).',
  'imdb-watchlist-unexpected-page':
    'IMDb returned a page that is not a list page. Its layout may have changed; nothing was read from it.',
  'imdb-watchlist-invalid-response': 'IMDb returned a list page that could not be read.',
  'imdb-watchlist-incomplete': 'IMDb returned an incomplete list, so none of it was used.',
  'imdb-watchlist-size-limit': 'The IMDb list exceeds the supported size of 5,000 titles.',
  'imdb-watchlist-timeout': 'Reading the IMDb list did not finish within its time limit.',
  'imdb-watchlist-changed-during-read':
    'The IMDb list changed while it was being read; it was not used.',
  'imdb-watchlist-redirect-denied': 'IMDb redirected outside www.imdb.com, which is not followed.',
  'imdb-watchlist-configuration-invalid': 'The IMDb list configuration is not supported.',
};
/** The operator message of an IMDb outcome, or null for any other code. */ export const imdbDiagnostic =
  (code: string): string | null =>
    Object.hasOwn(imdbDiagnostics, code) ? imdbDiagnostics[code] : null;
