# Bandcamp fixtures

These are excerpts of public JSON responses captured on desktop from
`autocomplete_elastic` and mobile API version 25. Search responses cover tracks,
albums, artists and labels. Release responses cover paid, fixed-free, zero-minimum
name-your-price and purchase-only tracks. The page responses cover an artist
and a label with credited releases by different artists.

Names, IDs, page and artwork addresses were replaced consistently. Search
statistics, locations, signed stream parameters and unrelated fields were
removed or replaced. Tests serve the responses from a local HTTP handler.

The album thumbnail preserves the unprefixed form from autocomplete. Tests
check that requesting release artwork uses the CDN's a-prefixed form.
