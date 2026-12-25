The five RSS samples are single-item excerpts of the saved feeds in
[bobby-brennan/rss-parser](https://github.com/bobby-brennan/rss-parser/tree/master/test/input)
under their original filenames. Descriptions and contact details are omitted.
The small iTunes record is from the Nerdcast response in
[Fazendaaa/podsearch_bot](https://github.com/Fazendaaa/podsearch_bot)
(searchCommand.json), reduced to the fields the client needs and one artwork
address to check that it is ignored. The missing field, empty results, broken
JSON, XML rejection, OPML and transport failures are controlled variations.
No test contacts a publisher or Apple.

`YouTube` has excerpts of the public answers about the channel of NASA: two
entries of its feed with shortened descriptions (the third one, a Short, has
its names replaced) and two entries of each of its lists. In the list of found
channels the names and IDs are replaced. No test contacts YouTube.
