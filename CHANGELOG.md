# Changelog

All notable changes to this project are documented in this file.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), versions follow [Semantic Versioning](https://semver.org/).
Names of screens and buttons are quoted as they read in the English interface.

## [1.2.0] - 2027-01-02

### Added

- Spanish, Portuguese, German, Turkish and Polish, beside English and Russian, on the phone and in the desktop client. The app takes the language of the system; choose another one in the Android settings of the app, or on the computer in the settings, “Appearance”, “Language”.
- New music from the network for all your mixes, not only for a few. The app looks for artists similar to yours by their IDs in MusicBrainz, and most files have none. Now it finds the ID once a day on Wi-Fi, by the name of the artist and the title of one of their tracks: in ListenBrainz, and in MusicBrainz when ListenBrainz does not know them. History and ratings are not sent. “Similar artists and new releases” in the external services switches it off, and its description says what is sent.
- Desktop: the computer finds similar artists by itself, as the phone does. Mixes made on the computer had no new music of their own before.

### Changed

- The mixes of a day are made anew, all together. No mix has a track that any mix of the day before had, unless your collection of that music is too small for it, and the same music does not stand in the same place two days in a row. A mix takes about a third of your tracks of its kind, so a kind with some fifty tracks makes a mix of fifteen or so, and goes round in three days.
- With more kinds of music than places among the “Mixes”, the ones that were not there lately get their turn.

### Fixed

- A mix no longer stays on Home for days with the same tracks. When a kind of music had no new mix, its card kept the old one for up to two weeks, beside the new ones.
- Music that you play much and also skip much is back in the mixes. After enough skips, a whole kind of music could go from them.
- Desktop: only the open page is marked at the side. After a change of the theme or of the colors, the pages you had left were marked as well.

## [1.1.0] - 2026-12-27

### Added

- “Report a bug” in the settings, under “About”, on the phone and in the desktop client. It opens a new issue on GitHub with the version of the app, the system and the device filled in, so only the description is left to write. The app sends nothing itself, and says that the report is public before it opens the browser.

### Changed

- Android: the app reads your files in a process of its own during the first scan, a large import and the search for lyrics in them, so the long memory clean-ups of that work no longer stop the interface. Mixes are made and possible duplicates are searched for there too. The process ends a minute after the work.
- Desktop: the bottom bar, the full player and the queue have no “⋮” any more. The heart, “Download” and the thumb down stay in sight, “Add to playlist” has a button of its own in the full player, and a track that waits in the queue has a cross that removes it. The whole menu is under the right button of the mouse, on the menu key and on Shift+F10. Tracks in albums, playlists and mixes keep their “⋮”.
- Desktop: in the queue, Delete removes the focused track, and Alt with the up and down arrows moves it. The name of the track in the full player leads to its album in a narrow window too.
- “Add to playlist” in the menu of the player opens your playlists at once. It opened another menu, where it had to be pressed again.
- The phone gives the interface and the music the processor first. Downloads from YouTube and other sites, reading the tags of your files, the lyrics in them and the search for possible duplicates take what is left, so lists scroll more evenly meanwhile. What you wait for on the screen, such as a suggested track you started, is as fast as before.

### Fixed

- “Library health” tells what it needs from you: what the card on Home asks about stands at the top under “Needs your decision”, with what to do in each line. Before, “Review” opened a report where the check of the names and covers turned green, and nothing said that a pair of copies or the edition of an album still waited for a choice.
- The card on Home goes away as soon as nothing is left to decide. It could stay until the next look in the background when the songs were no longer copies of each other, and it asked about copies that the app joins by itself after the song has played.
- “Possible duplicates” shows the copies that need a decision first. A song that is on an album and on a collection as well stands apart under “Fine to keep as they are”.
- Two copies of a song that you keep as different tracks, or bring back with “Revert”, stay two on the paired device as well. It could make one of them again and move the copy to the trash on both.
- The phone says that the connection was lost when Wi-Fi goes away in the middle of a sync. It said that the sync was cancelled.
- Desktop: “Play” and “Shuffle” of an album stand side by side after a narrow window is made wide. They lay one over the other, without their labels.
- Desktop, Windows: removing the client after an update leaves no file of the former version in its folder.

## [1.0.0] - 2026-12-26

### Added

- A thumb down, “Don't recommend this”, stands beside “Download” of a suggested track that is not in your collection: in the player, in the bottom bar of the desktop client, in mixes and at the current track of the queue. The app no longer suggests the track, and goes on to the next one when it plays. The same press again takes it back.
- Every track of the queue has a menu, also the one that plays and those under “Played”. It is the same menu as in the library: to the album and the artist, to a playlist, share, “Don't recommend this” and the rest. A track of your collection that waits in the queue had only “Remove”, “Move up” and “Move down”.

### Changed

- The app for the phone and the desktop client both have the version 1.0.0. A release brings what is new in it: a file for Android, for Linux and for Windows, or only some of them, with a link to the current version of the rest.
- The heart of a suggested track comes in place of “Download” once the track is in your collection. An empty heart beside “Download” did the same thing, because a heart downloads the track as well. It is still in the menu, and by a double tap on the cover; a heart you gave shows in place of the thumb down.

### Fixed

- A page opened from the menu of a track in the queue no longer stays behind the queue.
- The card on Home that asks for a decision about your library also appears right after the first start of a new version. It waited for the next change in the library.
- Desktop: in the bottom bar the cover and the name of the track light up as one rounded card under the pointer. The fill used to touch the edges of the window and end right behind the last letter.

## [0.23.0] - 2026-12-26

### Added

- Two copies of one song become one by themselves when there is no doubt: the same artist, the same name and the same sound, or the same length where the sound is not analyzed. The copy in an album stays, unless the other one is clearly better. The spare one goes to the trash, and its plays, its heart and its places in playlists go over to the one that stays. “Fixed automatically” in “Library health” lists it, and “Revert” there brings both back for good. A song you take back from the trash stays as well.
- An album that came to the library in parts, for example from a folder, from a download and from the phone, becomes one album in the order of its track list, when the artist and the name are the same. An album whose every song is the same file as in another one is folded into it. Two different editions stay apart. Both can be reverted at the same place.
- Home asks when your library needs a decision: a song that seems to be there more than once, an album that fits several editions, an untidy name. “Review” opens the list, “Later” puts the card away until there is something new.
- “Possible duplicates” in “Library health” also finds copies by artist and name, not only by sound, such as the same song from two sites at slightly different speeds. The desktop client has the list too.

### Changed

- The app for the phone and the desktop client come in one release on GitHub when both are new. Version 0.1.0 of the desktop client does not find such a release by itself: download this one once from the README, and from then on it updates itself as before.

### Fixed

- New music from the computer comes to the phone also while the phone plays. Before, the sync waited until the music was paused.
- With the app closed, the phone looks for the computer about every hour instead of every four.
- Desktop: names are tidied by themselves. The app waited for an analysis of the sound that only the phone makes.
- Untidy names no longer wait for MusicBrainz when it does not answer, and a new song is recognized before the lyrics of the others are looked for.
- A title that begins with several artists, such as “Artist x Artist - Song”, is tidied as well.
- Desktop: Chinese, Japanese and Korean titles and lyrics can be read on a system without a font for them. They were empty boxes.
- Desktop: the AppImage starts on systems with glibc 2.35, such as Ubuntu 22.04. When the library that plays the music cannot be loaded, the message says why.
- Desktop: the app no longer crashes when it is closed.
- Desktop: what an interrupted run left unfinished, such as an import, a download or a change of tags, is settled at the next start, as on the phone.
- Desktop: a setting that could not be saved, for example on a full disk, is no longer taken for a saved one: choose it again, and it is written.
- A sync that begins right after another one is no longer stopped by the end of the first.
- A saved radio station does not come back at the start when internet radio has been turned off.
- “Next” and “Previous” of the radio follow the list of favourite stations as it is now, also right after it changed.
- When the list of paired devices cannot be read, the app stays open.
- “Tidy names and covers” in “Background processes”, started by hand: a pass that was interrupted, or lost the Wi-Fi in the middle, is no longer shown as done and passes no file over. Albums are gathered only after all the names.
- The menu of a network track no longer opens over the next track when the track changed, or the player was closed, while the menu was loading.
- The search field no longer stays in listening when the speech recognition starts too late.
- A download whose cover changed while its row was off the screen shows the new cover.

## [0.22.0] - 2026-12-25

### Added

- A desktop client for Linux and Windows. It comes as an AppImage and as an installer, with the library that plays the music inside, finds a new version by itself and installs it with one button, as the app on the phone does.
- The desktop client is made for a computer: a sidebar with your playlists that can be collapsed, a bar at the bottom with everything about what plays, the queue as a column beside the page, the lyrics beside the cover, menus at the pointer, and a window that stays in the tray while the music goes on. “When the window is closed”, “Tray icon” and “Start with the system” are in “Settings”, “More”.
- Desktop: “Add music” in the library adds files or a whole folder, and both can be dropped on the window. The copies go into your music folder, sorted by artist and album, and from there to the paired phone.
- Desktop: mixes, My Radio and the queue also play tracks that are not in the collection, when yt-dlp is installed. What has played is kept on the computer, within the size set in “New music storage”.
- Desktop: “Share” puts the link to the track on the clipboard and says so.
- Sync between the phone and the computer in your own network: “Sync with a computer” and “Sync with a phone” in “Settings”. Scan the code of the computer once; from then on both stay together by themselves while they are in the same Wi-Fi. New music, corrected names, likes, excluded artists, playlists, listening history, podcasts with their places, the settings of the recommendations, autoplay, crossfade and loudness leveling go both ways. When both devices changed the same thing, the later change wins. What you deleted on one device goes to the trash of the other one, and can be restored from there.
- “Continue where you stopped”: what you played on the phone waits on the computer in the same queue at the same second, and the other way round. Nothing starts by itself, and “Bring back my queue” in the queue returns the one you had.
- The phone and the computer are one player while both are in use in the same Wi-Fi: when one of them plays, the other shows what plays there, and its buttons control it. They never play at once by accident: music you start on one ends the music of the other. Turn “Continue where you stopped” off to keep two separate players.
- The phone controls the music on the computer: “Audio output” in the player opens the output switcher of Android, where the paired computers now stand beside the speaker and the headphones, each with its own volume. Choose one, and the music goes on there at the same second. The player, the notification, the lock screen and the volume keys of the phone then control the computer, and any album, mix or station you start plays there. “This phone” brings the music back.
- The computer controls the music on the phone in the same way: the button “Audio output” in the bottom bar lists “This computer” and the paired phones. The phone can be chosen while Pocket Music is open on it or plays music, in the same Wi-Fi.
- “The same mixes”: one device makes them, the other takes them over, so both show the same tracks.
- Every paired device has its own switches: “Sync automatically”, “Continue where you stopped”, “The same mixes” and “Copy music files”.
- When the password store of the computer is gone for good, “Forget the saved password” in the settings of Soulseek starts anew.
- A song downloaded as a single joins the rest of its album when the library has it: the app reads the track list of the album on YouTube Music, and the song gets the album, its number and the year. Only songs downloaded from YouTube Music are moved, never an album you have corrected yourself. “Library health” shows the change, and there it can be reverted.
- Desktop: the app puts names, covers and albums in order, finds lyrics and looks for new tracks by itself while you use it.
- “Exclude artist” in the menu of a track, in the library, in mixes and in the player, and in the message after “Don't recommend this”, where the button names the artist: the app no longer suggests this artist. “Restore artist” at the same place takes it back.
- Podcasts from YouTube: subscribe to a channel or a playlist in “Add by link” or with “Find a YouTube channel”. “Subscriptions” shows how many new videos there are since you last looked, and you listen to their audio or download the ones you choose, several at once with “Choose episodes to download”. Nothing is downloaded by itself, and YouTube has to be on in “Sources”.
- A link to a YouTube channel shared to the app offers “Subscribe” instead of a download, and opens the channel if you already follow it.

### Changed

- One answer to a track in place of five: the menu of a track, in the player, in mixes and in the library, ends with a thumb down, “Don't recommend this”. The app no longer suggests the track and plays less of what is like it; a track the app put on gives way to the next one. The same press again takes it back. The player keeps only the heart, and “Exclude artist” stands beside the thumb.
- Tracks of an excluded artist stay in mixes and in the queue in grey, marked “Excluded”, and are skipped; a tap on the row plays one. If such a track is playing in a mix or the radio, the next one starts.

### Removed

- “Don't count this session”. What it left uncounted stays so, and “Don't count in recommendations” of a playlist works as before.
- The two thumbs in the player, and “More like this”, “Not now”, “Never” and “Why this track” in the menus and in the rows of mixes. What you answered with them before still counts.

### Fixed

- The text of a short message without a button stands in the middle of its plate.
- The list of episodes no longer moves when you start an episode or a download ends, and “Download new episodes” and “Unsubscribe” no longer stick to the edge of the screen.
- Editing one name of a WebM song that was copied from a folder keeps its other names: the title, the artist, the album and the number.
- An excluded artist no longer comes back in joint tracks, under another name, in “Similar artists”, among the artist radios on Home or in new releases.
- A song you disliked no longer comes back as another copy of the same recording.
- After you remove a podcast, the episode that plays goes on to its end and no further episodes of it start.
- Emptying the trash deletes only the very files you sent there. A file that was changed or moved to another folder since stays, and its track is back in the library.
- Nothing in the collection is deleted or written through a link to another folder, and temporary files never overwrite a file of the same name.
- A song put into “Inbox” again while it is in the trash is back in the library, and the file in “Inbox” goes only when the library has a whole copy.
- After you edit tags, files in your own folders stay where they are. Only files the app has placed itself move to the folder of the new artist or album.
- The previous copy of a song is kept past its 30 days while the copy that replaced it is missing or damaged.
- An archive in “Inbox” with several different pictures stays there after its music is imported.
- When the main file of a track cannot be reached, another copy of it plays.
- The description of a podcast no longer shows HTML tags.
- In long lists a row no longer moves away from the left edge after it has changed.

## [0.21.0] - 2026-12-22

### Added

- Rename a track from the player: hold its title for a second, and a field with the keyboard opens. The new title goes into the library and into the tags of the file, with “Undo”. A network track, a station, an episode or a preview cannot be renamed, and the app says so.
- “Go to album” in the menu of a network track, in mixes and in the player: finds the album of the track on SoundCloud, Bandcamp or YouTube Music and opens it with all its tracks.
- “Whole album” on the page of an album with one track or with gaps in its numbers: opens the album as its source has it, and the tracks you do not have can be downloaded there. For a track downloaded from SoundCloud it is the album of the same account.
- “Correct artist” in the player, by holding the artist for a second or from the menu, and in the menu of an artist: for tracks that came under the name of a SoundCloud account or under a misspelled one. The field offers the name from the title, the account and the artists of the library. It changes one track, with its tags, or all tracks of the artist. If the library already has an artist with the right name, the two become one: new tracks under the old name go there too, search finds the artist by both names, and “Undo” takes it back. Later “Separate artists” in the menu of the artist gives a joined name its own page again.

### Changed

- “Mixes” no longer take turns between two sets of the same tracks: a track that was in the mixes of the last days steps back for a while, also when you did not play it, and other tracks of the same taste take its place. Each day a mix begins with another track, and its card names the artists it has most of that day.
- “Make mixes” in “Background processes”, started by hand, brings mixes with other tracks than the ones on the screen, and pressed again, others still. Before, it compared them with the mixes of the day before and brought nearly the same ones.
- A track you answered with “Less like this” is no longer played by itself in a mix, the radio or another list the app made: it stays in the list in grey, marked “Disliked”, and is skipped, also when the mix is played again. A tap on its row plays it. It is not put into new mixes and is not suggested again, until you take the answer back in its menu, press the heart or choose “More like this”.
- Lyrics LRCLIB does not have are taken from YouTube Music, with time marks when it has them: for a track downloaded from there by its ID, for any other by the artist and the title. “LRCLIB” in “External services” switches the whole search off, and with YouTube Music switched off only LRCLIB is asked.
- While there are no mixes, “Mixes” says exactly what a mix needs.
- Connections to YouTube and SoundCloud now work on more networks, and no longer hang again and again where a connection gets no answer.
- Large libraries are much faster: adding music, lists of albums, genres in the search, “Library health” and its “No cover” list, “Downloads” with thousands of finished downloads, actions on thousands of tracks, and importing a history or a list.
- “Continue” shows only the newest edition of a mix or another list the app made, where you last listened to it.
- “Restore?” no longer offers a backup without tracks: it offers the newest one that has them. The page of the restore opens at once and shows that the backups are being checked, and the list of backups says when only the private part cannot be read now.
- “Possible duplicates” also offers exact copies that lie in different folders.
- “Library health” says when the search for covers or lyrics is off and offers “Turn on”. An unfinished search goes on when you come back.
- Account transfer keeps opened and closed lists as they are after each answer, and the import of a history shows that it is adding to the library.
- A podcast download that waits or failed can be removed with “Delete download”.
- Tracks a metadata service did not answer about no longer hold up the others: the ones not looked up yet go first.
- In the network mode of the search only the chips that filter its results are shown.
- The explanation on an empty page is shown in full, and its button can be reached with a large font on a low screen.
- “Statistics” no longer counts “Unknown artist” and “Various artists” as artists, and artists and tracks heard only by streams no longer look like buttons there and in the recaps.
- An answer that is on, such as “Less like this”, has a check mark in the menu of the track.
- The app no longer wakes the phone every two seconds to look at an empty “Inbox”.
- An action that fails, such as adding files, saving the queue as a playlist or a button of “Downloads”, now says so.

### Fixed

#### Playback

- Pages of albums, playlists and mixes open at once, also with a long queue.
- A mix under “Continue” starts in Android Auto. “Continue” is not offered on a page with nothing left to play, and says so when it cannot start.
- What you chose last plays: an album or “Continue” pressed before something else no longer takes its place late.
- New tracks of mixes and the radio from YouTube are received ahead again and start at once. A stream came hardly faster than it plays, so the app got only a few tracks ready in a night; now each takes seconds. And since a December update of yt-dlp each address took about 15 seconds to find, in the background a minute and more.
- Music starts without a pause when many files next to the track have gone.
- A preview that is still loading no longer interrupts music, a station or an episode you started meanwhile, and the mini player shows at once what you chose. Previews keep playing over Wi-Fi with the screen off.
- The sleep timer “End of track” also ends with a preview, and the queue waits at its place.
- A paused episode moved to its end no longer starts the next one, and a downloaded episode that waits after a streamed one stays when podcast streaming is switched off.
- Asking by voice for music during a station or an episode returns to your queue, and leaves them playing when the queue cannot play.
- “Lyrics” no longer follow the position of an episode or a station, and the player no longer shows the format or opens the artist of the previous track.
- A tap on the artists in the player, and “Go to artist” in its menu, let you choose when a track has several. Before, only the page of the first one opened.

#### Library and tags

- A file that could not be read for a moment no longer disappears from the library, loses its tags or is offered for deletion, and one damaged file no longer stops the scan, the adding of music or other downloads.
- MP3 and FLAC files with two tags in a row appear in the library, and long tags written by old iTunes are read.
- An embedded cover that cannot be shown no longer replaces the cover of the folder, and a photo from the phone chosen as a cover is no longer turned on its side.
- Lyrics are looked for in the background for the whole library. Tracks that were copied from a folder long ago, found by a scan or restored from a backup used to be left out until you pressed “Find lyrics”. LRCLIB is asked no faster than it allows now, and a short pause it asks for is waited out instead of ending with “unavailable”.
- “#” in the letter index leads to the names that begin with a digit or a sign.
- Tags you edited are no longer lost when the storage is full, when a file cannot be read for a moment, or when you search MusicBrainz again. What you typed or cleared yourself stays when you then choose an edition.
- A change of the tags that was interrupted is finished before the next one and no longer leaves a second copy of the track, and a track deleted for good meanwhile no longer comes back.
- Undoing a change of the tags or of a cover brings back what was there before, goes on when one file fails, and says when not everything was put back.
- Lyrics with a time for every word show without the times, and sign-in pages of Wi-Fi networks are no longer taken for lyrics, covers or answers about a track.
- A cover the archive refuses no longer pauses the covers of other albums.
- Import no longer gets stuck on one file, keeps the other shared files when one cannot be read, and says when an original could not be deleted.
- Sharing an album you already have, with a second file of one track, no longer adds everything as new without asking.
- A track uploaded to SoundCloud or YouTube as “01. Song - live” or “6. Artist - Song” no longer gets the number and the song in place of its artist. Tracks downloaded from SoundCloud with such names are put right by themselves, and “Library health” can undo it.
- A new title or artist of a track downloaded by itself no longer renames its album to the name of its folder, and a WebM download, which has no tags of its own, keeps its other names.

#### “Library health”

- Undoing a move to the trash never overwrites another file, and a file that could not be put back is tried again at the next start.
- “Fix tags” can still be undone when the storage was disconnected right after the change.
- An interrupted replacement of an album is finished or cancelled instead of waiting forever, and leaves no files behind.
- One album or track that fails no longer stops “Find covers” or “Find lyrics”.
- “Edit tags” offers to try again when the tags could not be read, and a number the file had wrong no longer stops the change of another field.

#### Backups and restore

- The last backup with tracks is no longer deleted after a week of backups of an empty library, and a backup that cannot be read for a moment is no longer called damaged or deleted.
- A restore that failed halfway can no longer bring back the library from before an earlier restore or leave an empty one in its place, and one music file that cannot be read no longer stops it.
- “Back up now” no longer fails when the system stops the nightly backup at the same time, and a brief error of the key storage of the phone no longer asks for the password of the backups.
- A track whose adding or replacement was interrupted is no longer lost.
- Exported playlists get proper names in any script and with emoji, and never overwrite or delete your own files in the folder.
- One failed step at the start of the app no longer holds up lyrics, downloads and automatic backups.

#### Downloads

- Songs of one album that were downloaded one by one from SoundCloud are one album again. Each of them made an album of its own under the same name; those are put together by themselves.
- “Clear” in “Downloads” no longer stands there without a use. A better copy that still waits for the other tracks of its album was listed under “Done”, and “Clear” passed it over; now it waits under “Waiting”, and “Clear” is there only when it has something to clear.
- After you replace the file of a song, the player goes on with the new copy at once, from the same place, also when the song is playing. Before, the old file played on until the song was started again, while the player already showed the quality of the new one. While a copy you approved takes the place of the file, its row says “Replacing the file”.
- “Replace” of a better copy always leads on. When the owner of the copy on Soulseek is offline, the app looks for another copy at once. A copy of the same recording that is cut a little earlier or later replaces the file without a question, and the lyrics keep their timing. A copy that sounds different is no longer thrown away without a word: the app says that the file is not replaced yet, and under “Needs review” in “Downloads” you can listen to the new copy, press “Replace anyway” or keep the old one. A copy the app itself turned down says why.
- “Download” on a copy the nightly check of the wishlist has already found starts at once instead of waiting for the night, and so does a shared Bandcamp or Soulseek link. “Retry” on an album the nightly check queued follows “Wi-Fi only” as it is set now.
- A better copy you choose yourself is downloaded also when an automatic replacement or a nightly find of the same track is waiting.
- A download the system interrupted, or whose connection broke in the middle, is tried again instead of being shown as unavailable, and the failed tracks of an album are retried together.
- A downloaded file is no longer lost when the download process breaks while the file is checked, and downloads no longer stay stopped until a restart when their first check fails.
- A track saved from the radio or a mix is downloaded from the network when its stored copy cannot be used.
- A video blocked in your country says “Unavailable in your region”, and a Bandcamp track blocked there no longer stops the rest of its album.
- “Undo” after removing a track from “Wishlist” keeps its running download, and “Retry” on a cancelled album or playlist keeps the covers.
- When several links are shared at once, one that fails does not stop the others.

#### Sources, import and podcasts

- Turning YouTube or automatic updates off during an update of yt-dlp, or a bot check of YouTube, no longer rejects the new version.
- Soulseek connects again by itself after its server was away for a while, and its settings that could not be saved no longer say that Soulseek is unreachable.
- Soulseek results such as “U2 - One” keep their artist, albums and tracks with numbers for names, such as “1989” or “4:44”, get the right year and length, and SoundCloud tracks of artists with a dash in the name show the artist and the title.
- Import reads more lists: files in UTF-16 and Windows-1251, titles with a quote mark, lengths over an hour and dates such as 31.12.2023. It no longer hangs when it cannot be saved or is cancelled, and an import that was saved is no longer reported as failed.
- A podcast download on a full phone stops and frees its space, “Export OPML” that fails or has no subscriptions to save keeps the file saved before, episodes with an unusual date no longer show 1970, and a podcast whose feed has moved shows “Subscribed” in the search.
- The search of the radio no longer shows “Nothing found” while you type, and finds other servers when the known ones are gone.

#### Mixes and discoveries

- A small mix comes out again after a day's break, not only once, and the mixes are no longer stopped or cut short by a track that is removed, hidden or excluded while they are made.
- “New Releases” no longer offers releases of an artist you excluded, including joint ones.
- The list of mixes shows an error with “Retry” when it cannot be read.
- Copies of streams no longer stay in the storage of the phone after the app was closed in the middle of measuring, and after two quick changes of the limit of the stream cache the last one applies.

#### Search and interface

- Covers in the network results no longer stay empty after a jump back to the top of the list.
- A change of the library made while the search index is being built no longer stays out of the results, and a long list of results keeps its length when the library changes.
- A network search that breaks off keeps what it found, says “The search was interrupted” and offers “Retry”, and a source switched off at its start no longer keeps it searching.
- Opening the app from the recent apps no longer repeats an old shared link or an old tap on a notification or the widget, and shared files that were not received yet are taken again.
- The app no longer closes when the file picker of the system fails in the step that adds music.
- A recent playlist in the search shows its own cover, follows changes of its tracks and is read by its full name by the screen reader, and a press on a recent query is no longer lost while the library is being scanned.
- Notes about artists in the search and the heading of the tracks of a SoundCloud account follow the language of the interface.
- The menu of a track from the network, or of one in the queue, shows its cover, and the buttons “Listening” and “Recommendations” of “Statistics” stand apart.
- The clock and the icons of the status bar no longer stay black on a dark page after a slow start or when the system opens the app a second time, and no strip of the page beneath shows above “Restore from backup”.
- After the system opens the app a second time, “Add files” opens the picker, the app does not count as being in the background, car mode keeps the screen on, and the strips of a scan and an import are shown once.
- “Download now” on a mobile network allows only the downloads its question was about.
- On the page of the radio the search, the filters and the stations scroll together.
- With a large font track numbers of three digits, long MusicBrainz lines and the chosen chip are shown in full.
- The same message no longer appears several times in a row after repeated taps.

## [0.20.0] - 2026-12-17

### Added

- “Quick setup”: Soulseek (a free name and a password are enough for a new account), better quality, Wi-Fi and battery on one page, and all of it can be skipped. It opens once after the first start; after this update Home offers it in a card. Later it is in “Settings”.
- “Library health” shows whether names, covers and album folders are in order: green when they are, yellow with “Tidy now” when something can be done, or “Turn on” when “Tidy names and covers” is off.
- “Work on battery” in “Background processes”: background work goes on without a charger while the battery has more than 30 % and battery saver is off. It is on by default; when it is off, this work waits for charging.
- “Tidy names and covers” in “Background processes”: on Wi-Fi the app removes numbers, repeated artists, site names and video labels from track names, in the tags and the names of the files too, and replaces poor covers of identified albums. Where it can, it recognizes the track by sound.
- “Untidy names” and “Fixed automatically” in “Library health”: fix or keep the names the app is not sure about, and “Revert” what it fixed itself, the name of the file included.
- “Tidy names and covers” gathers scattered tracks into their albums: tags, track and disc numbers, one cover, and one folder per album, so Soulseek peers see whole albums. “Fixed automatically” shows how much of each album is there and takes it back as a whole.
- “Scattered albums” in “Library health”: when tracks fit several editions, choose one or keep them as they are.
- A replaced cover is also written into the files of the album; booklets and other pictures stay.
- The original files of tidied names and gathered albums are kept for 30 days with the other replaced copies, where you can put them back; when that space is full, tidying waits. An original whose new file is gone or was changed outside the app stays longer than 30 days.
- “Good enough quality” under “Find music in better quality” in “Background processes”: “Standard” (Opus 128, MP3 and AAC 256), “MP3 320” (also MP3 V0, AAC 256 and Opus 160) or “Lossless”. Music that reaches it is not searched for again, the report “Below quality target” follows it, and of the copies that reach it the smallest is offered: an MP3 320 before a FLAC, which is offered only when no lossy copy reaches the goal. Offers that are no longer needed under the chosen quality go away. An album is weighed by each of its tracks, so one track below the goal is enough, and a file is weighed only after its analysis has measured it.
- “Find music in better quality” checks every album of the library, also the imported ones and those found in a folder, and single tracks too. A better copy of a track waits in “Downloads → Better copies found” with “Replace” and “Don't offer”, like an album.
- “When a better copy is found” under “Find music in better quality”: “Offer” (as before) or “Replace automatically”, which asks once and explains what it does. A copy the check is sure of (the same recordings, every track of the album, lengths within three seconds, a gain for every track under the chosen quality) is then downloaded by itself: only on unmetered Wi-Fi while the phone is not in use and is charging, or “Work on battery” allows the work, at most 20 tracks and 250 MB a day, also for imported files. The sound of the copy and of the file is compared over the whole track: both stereo channels, the balance of the frequencies, the loudness and the peaks. This comparison does not yet confirm copies by itself, so every copy downloaded automatically waits in “Needs review” for your press; one the phone stopped waits for the next run. An album is replaced whole or not at all, and choosing “Offer” again takes back whatever has not replaced the files yet. The previous files are kept for 30 days, within 2 GB: “Downloads → Replaced automatically” lists what was replaced, and “Restore previous” brings the files back and the copy is not offered again. A copy that does not download stays an offer and says it is not available for now. The privacy journal names these downloads “Automatic replacement of copies”.

### Changed

- “Soulseek marks” moved from “Background processes” to “Settings → Soulseek”.
- The answers of the questions before a feature is turned on, such as “Turn on” and “Not now”, stand side by side with a gap between them.
- “Downloads” and “Wishlist”, and the two modes of the search, no longer touch each other.
- The analysis of the collection follows “Work on battery”, so “Analyze only while charging” is no longer in the settings.
- “Settings → Soulseek” explains that no sign-up is needed: a new name and password create the account at the first “Sign in”.
- Network tracks start faster: the JavaScript challenges of YouTube, which took 8 to 15 seconds per track in the bundled QuickJS, are now solved by V8 from the phone's WebView. Phones whose WebView cannot run them keep QuickJS.
- Mixes keep to one kind of music: hip hop, electronic music, rock, pop, classical music, jazz and folk no longer meet in one mix, even when they sound alike, so dubstep stays out of the rap and classical music out of the electronic mix. The kind comes from the genre tags of a track, then from the styles the sound analysis heard in it, and for a track with neither, from the other tracks of its artist. Tracks whose kind is unclear make mixes only among themselves, a kind with too few tracks for a mix stays out of the mixes, a kind the sound analysis has not reached yet still gets a mix of its own from its tags, and a small kind keeps its mix beside several of a large one. New tracks from the network come only into a mix of their kind, judged by the styles heard in their fragment once it was analysed; fragments analysed before this version are heard once more for that. A mix without a known style is named after its kind. The first night after the update may number the mixes anew; the earlier mixes stay on Home until the new ones come out.

### Fixed

- Long lists, such as “Downloads”, no longer stick or jump back while you scroll them.
- The shelves of Home, such as “Mixes for you”, scroll to their last card and stay there.
- The round buttons of “Now playing” stay in one row when “Lyrics” appears.
- A Soulseek download waits in a peer's line for 30 minutes at most, then takes another copy or asks you to choose one, so it no longer keeps the phone awake all night.
- A copy titled as a new recording of the song (“Taylor's Version”, “Re-Recorded”), a clean or edited version, or another mix or take (“Club Mix”, “Alternate Take”, “Mono”) is no longer taken for the same recording by the copy check, and two different mixes or takes are told apart.
- A copy whose sound could not be lined up with the file waits in “Needs review” instead of being refused as another recording.
- Reverting an edit of the tags also removes a track or disc number the file did not have, and an MP3 that has only a year keeps it as a year.
- A cover you choose in the tag editor replaces only the front cover of the files: booklets, back covers and other pictures stay.
- While a file in your music folder is rewritten, the original is set aside, never written over, until the new file is checked. It stays with the replaced copies unless the new file has the same sound and all the other tags.
- Tags filled in from MusicBrainz keep the version in the name of a track, such as “(Live)” or “(Remastered 2011)”.
- Restoring a backup keeps your own edits of tags, also those not written into the files yet, “Keep as is”, and your decisions about names, covers and albums.
- A track of a mix or the radio that plays from the network for the first time has 30 seconds to start instead of 10, counted from the press, and shows that it loads all the while: on a phone the address of its stream may take 10 to 20 seconds to find. Before, such tracks were skipped one after another. A stream that stops after it began, also one whose beginning was on the phone already, still has 10 seconds.
- A press on the next track while its address is being found goes on with that search instead of beginning anew, and a next track whose address only takes long is no longer skipped before its turn.
- The tracks from the network of new mixes are received in the night right after the mixes are made, before older ones, under the usual conditions of the ready stock (Wi-Fi without a data limit, the phone not in use), instead of waiting for the next run of the stock. In the morning they start at once.
- Every mix gets new music from the network, not only “Mix 1”. The night search for new tracks looked only around the largest part of your taste, so nearly everything it found went to the first mix. It now looks for new artists around each mix, the larger mixes getting more of the search and the radio keeping a part of its own, and the store of found tracks is shared the same way: when it is full, tracks of the parts that hold more than their share make room, also ones offered before, while liked ones stay. A night of searches cut short by music or the app goes on with the parts that are behind. A new track goes only to a mix it is clearly connected with; mixes of the same artists that differ by sound share such tracks instead of the first one taking them all.
- “Replace” of a better copy found in “Downloads” downloads the very copy the check found. Before, it searched again and, when the Soulseek peer who had the copy was offline, showed “No better copy found” and downloaded nothing. When the peer is offline now, the offer stays and says the copy is not available for now, with “Search again”.

## [0.19.3] - 2026-12-16

### Fixed

- After the language of the app is switched, “Now Playing” names the current queue in the new language: “Playing from “Tracks”” no longer stays in the old one. This holds for the queues the app names itself: tracks of the library, the queue, top tracks, the library health report and a search.

## [0.19.2] - 2026-12-16

### Fixed

- The library no longer empties itself when Android lists the music folders as empty while the files are still there: before a file is marked missing, the app looks it up by its path and keeps it when it opens. Some Android 17 builds do this after an update of the app, and Home showed “Your music will appear here”.

## [0.19.1] - 2026-12-16

### Changed

- “Volume leveling” brings the music to −14 LUFS, the level of the streaming services, instead of −18 LUFS: loud recordings are turned down by about 5 dB instead of 9, and Pocket Music plays as loud as other apps.

### Fixed

- Tracks that mixes and the radio play from the network are leveled too. The app measures a track as soon as it has its whole stream, a track of the ready stock before it plays; until then it is turned down as a loud recording. Before, such a track played about 10 dB louder than a downloaded one next to it.

## [0.19.0] - 2026-12-16

### Added

- “Settings” → “About” has “Website” with the address of the site of the app; a press opens it in the browser.

### Changed

- The site and the README show the app with a real library: new screenshots, a banner, questions and answers, and a preview picture for links to the site.

### Fixed

- The page of a shared link no longer says that the link is damaged in a browser that kept the page script from before 0.18.1.

## [0.18.1] - 2026-12-16

### Changed

- A link from “Share” opens the card of the track in Pocket Music at once, with its title and artist, instead of a link in the search field; nothing plays or downloads until you choose. The page of the link names the track too. A link sent before keeps opening in the search.

### Fixed

- The page of an artist from SoundCloud has “⋮” with “Never play” and “Restore”, as the one from YouTube Music.
- “Never play” on the page of an artist from the network who is in the collection too excludes the artist there as well: the radio no longer plays the tracks of the collection.
- The search of “Recently played” finds a mix by the number its card has now.
- A damaged link of the site of the app is never downloaded: the search says there is no link in it.

## [0.18.0] - 2026-12-15

### Added

- “Downloads” has “Resume all” beside “Pause all” whenever something is paused, also while other downloads run. Before, it came only when nothing ran, and paused downloads had to be taken up one by one. The banner “Downloads paused” no longer has a button of its own.
- “Share” sends a short link of the site of the app. Its page opens the card of the track in Pocket Music with one press (nothing is downloaded until you choose), or tells where to listen to it and where to get the app. A file from Soulseek no longer has to be pasted into the search. The site with the download of the app is at https://tsarev-is.github.io/PocketMusic/.
- The page of an artist from YouTube Music or SoundCloud has “⋮” with “Never play”: the mixes, the radio and the discoveries no longer offer the artist, and “Restore” in the same menu takes it back.

### Changed

- Chips and quiet buttons have a thin outline, so their edge shows over a light backdrop too.
- Closing the app from the recent apps stops the music. The queue stays for “Continue”.
- The thumbs of a track the app chose stand apart in the player: “Less like this” at the left edge, “More like this” under the ♥. Side by side, a touch meant for one often gave the other.

### Fixed

- “Downloads” no longer jumps after “Resume” of a download. While it looks for a copy or waits at the peer it stays under “Waiting”, and its row keeps its height; only a download that receives its file moves to “Active”.
- The mark of a missing album track and the cloud of a track from the network stand in the middle of a row of two lines, level with the time, not beside the title.
- The mixes on “Home” are numbered without gaps: when a mix has no edition, the ones after it move up, “Mix 1”, “Mix 2”, “Mix 3” instead of “Mix 1”, “Mix 3”, “Mix 4”. The page of a mix, “Continue”, “Playing from”, “Recently played” and a saved playlist call it by the same number.

## [0.17.2] - 2026-12-15

### Changed

- “More” no longer has the page “Upgrades”. “Find albums in better quality” was a switch of “Background processes” already, “Soulseek marks” moved there too, and the trial of the upgrades, which could not be started, is gone.

### Fixed

- A track whose file was replaced while it played goes on with the old file to the end, but from the beginning again it plays the new one, also with “Previous” and with the repeat of one track. These two played the old file over and over.

## [0.17.1] - 2026-12-15

### Fixed

- “Downloads” and “Want to download” scroll evenly. Each row was built anew when it came into sight and its cover was read again; now the rows that left show the next downloads.
- “Home” scrolls evenly: its cards are drawn once and then only moved.
- A better copy that could not be downloaded no longer leaves “Downloads” without a word, as if it had replaced the file. The row stays for a week and says “Not replaced: the copy did not download”.

## [0.17.0] - 2026-12-14

### Added

- “Find a better copy” of an album also offers copies from Soulseek that have only a part of it, from a quarter of the tracks, with their number: “MP3 320 · 19/34”. The other tracks stay as they are. Each copy from Soulseek shows its size, the queue and the speed, whole copies stand first and, at the same quality, the faster one is above. A copy chosen while another one still waits takes its tracks over.

### Fixed

- Lists scroll more evenly. A row that comes into sight takes the place of one that left instead of being built or styled anew: the library, the mixes, the queue and the search make up to twenty times less garbage on the way. Covers seen a moment ago are there at once, and while a list stands still the next rows of the mixes, the queue and the search are prepared.
- What changes by itself no longer interrupts a fling. The progress of downloads was worked into the whole list several times a second on every page; it now waits until the list stands still, as do Home, the answers of the sources in the search and the strip of the scan.
- Lists no longer jerk now and then while music plays or the library changes. The app cleared its memory in the middle of a scroll, and the screen stood still for up to a fifth of a second until Android had cleared its own; now this happens several times less often and without that wait.
- The title of “Home” stays in place when the finger trembles: it comes back after a clear movement, not at every point of it.
- The app no longer closes when the system starts the same background work twice.
- Soulseek is also asked for names as they are written, “Trümmerkönig” and not only “trummerkonig”: many answer to nothing else, so copies of anything with ü, é or ё in its name were missed. An MP3 320 folder whose owner does not tell the bitrate is recognised by the size of its files.
- When the owner of an album copy leaves Soulseek, the app tries a few more times and goes on without the tracks it did not get; they keep their files. Before, the replacement stopped for good and asked to choose another version for every track.

## [0.16.0] - 2026-12-14

### Added

- “More” has the page “Background processes”: one place to switch off what the app does by itself, from the mixes of the night and the search for new music to the new releases, the analysis of the collection and the updates. Without the mixes the last ones stay; without new music the mixes are made only of your own tracks. A switch that stands on another page too is the same switch.
- Downloaded albums can be checked for a better copy about once a month. Turn it on in “Downloads”, “Upgrades” or “Background processes”. What is found waits in “Downloads” and on the page of the album; nothing is downloaded or replaced without you.
- “Find a better copy” is in the menu of a track.

### Changed

- MP3 320, MP3 V0 and AAC 256 count as better than Opus: “Find a better copy” offers them, and a FLAC too when the file is not one of these. Before, it said that the copy already sounds good. Nothing is replaced without your press.
- “Find a better copy” of an album works also when some of its tracks are missing or hidden. The copy says how many of your tracks it has, and only those it makes better are downloaded. A track that does not fit or does not download keeps its file, the rest of the album is replaced; before, one such track refused the whole album.
- A copy you chose replaces the file as soon as it is compared and sounds the same, with “Undo”. Before, almost every copy waited in “Needs review” without a word. Only a copy that something speaks against still waits there.

### Fixed

- New music for the mixes and the radio is received ahead again. The phone was too slow to find the addresses in the background, the app took that for a refusal and rested for six hours, so the storage stayed empty. The addresses now come from one short request in place of half a minute of full processor load per track.
- A swipe over a track works on the phone also when the finger goes along an arc, moves quickly over a short way or starts on “More”. The list no longer takes the finger away while the row moves.
- “Hidden” on the page of an album opens and closes at once, and lists show what a touch has changed half a second sooner.
- A row no longer stays grey, as if pressed, when the system takes away a gesture of two fingers.

## [0.15.0] - 2026-12-14

### Added

- Single tracks of an album can be hidden: by a swipe to the left on the page of the album, or with “Hide” and “Hide other tracks” in the menu of a track. The hidden ones wait under the tracks in “Hidden” with “Restore”; they are not played, not counted and not downloaded again.
- The track that plays now is marked in every list of tracks: its title takes the accent and small bars stand in place of the number or over the cover. The rows of “Queue” show the covers.

### Changed

- In “Library”, use the plus beside “Playlists” to create a playlist, a smart playlist or a folder.
- Text fields have rounded corners in both themes, and the playlist track picker now shows covers and artists.
- A track by several artists (“A feat. B”, “A, B and C”) now belongs to each of them: it and its album are on the page of every artist, and the list of artists has no separate row for such a credit. The track still shows the credit as it is written, and names like “Crosby, Stills & Nash” stay whole. A number that got before a name (“6. A”) is dropped when you have tracks by “A”. The collection you have is sorted out once in the background; its files do not change.
- Hiding the track that plays starts the next one at once, and the hidden track leaves the queue and its history.
- Radio, autoplay, smart shuffle, mixes and discoveries spread out tracks by the same artist and skip intros, outros, skits, interludes and tracks under a minute unless you gave them a heart.
- Empty sections on Home take one line when there is an action you can take and stay hidden otherwise.
- “Downloads” with “Wishlist” opens from a button at the top of “Library” instead of a tab of its own. The number on the button counts only what waits for you: errors, choices, sign-ins and copies to check; a dot on “Library” tells about it on the other tabs.
- After “Download” the message has “Open”, and a touch on the ring of a running download opens it in the list; “Back” returns to the same results.
- The page of an artist shows the albums of YouTube Music as cards at once while MusicBrainz is still asked, then completes them in place; the row of plain names above them is gone. The order and the filters take one line above the albums. New albums go first (“Oldest first” brings the former order back), and the cards look as everywhere else.
- “Restore from backup” shows the backups as choices with the details of the chosen one on a card, and the first-run step “Where the music is” says what the search does and what skipping it means.
- “Statistics” shows the covers of albums and tracks, the artist beside a track and the time heard in large figures. “Mixes” has a picture for every list, “Wishlist” for every wish.
- Tracks from the network show their covers in “Now Playing”, the queue, the mixes, the notification and the widget. The picture comes from the service the track plays from, under the same settings as its sound.
- Choosing several albums keeps their covers and artists in the list, and the bar with the actions stands apart from it.
- Every list, page and sheet has the same thin scroll line, only while it moves; the queue no longer shows a wide scroll bar with arrows. The rows of sheets stand level with the heading, and “Sleep timer” and “Speed” mark the value in use.

### Fixed

- Editing a playlist clears the selection from a search and keeps the description even if you leave right away. The password sheet stays open while a backup is being restored.
- Hearts, “Never” and the listening history stay with a track when its MusicBrainz identifier appears, and artists or songs of the same name are no longer taken for one another, also after you change an artist in the tags.
- A swipe over a track works on the phone again: the areas of the system gestures were looked up inside the row instead of the window.
- Saved search results show the tracks that were downloaded or removed since.
- Tracks with no album or artist now show just the available details, without a stray dot.
- You can start typing as soon as a form opens and press Done on the keyboard to save a new playlist.
- If a preview fails, the player returns to the saved queue, and rescanning the collection leaves a paused preview in place.
- The home screen widget shows the station playing and lets you like tracks from the network.
- Search clears old results as soon as you edit the query and stops offering to download tracks you just saved. Switching album editions now shows the cover and track list for the edition you chose.
- Following an artist no longer opens a namesake's subscription, and album downloads skip live recordings and covers when you want the studio track.
- Imported wishes keep the track length from the list, and you can download a podcast episode again if its file disappears.
- The covers in “Library”, in the grids of albums, artists and playlists and in “Recently added” on Home no longer blink after every downloaded track: only what changed is built anew.
- The page of an artist of the collection no longer jumps under the finger and has no empty space above the picture.
- “Why this track” and the thumbs were missing while a mix or another list of the app played.
- Settings, Home, the trash, the hidden items and the lists of “Library health” say when they cannot read their data and offer to try again, instead of staying empty or closing the app; a search for music on the phone that failed is no longer remembered as one that found nothing.
- Restoring a backup keeps to the chosen one while the password is asked for, and the password is asked again after a touch beside its sheet.
- When MusicBrainz is overloaded, an open artist, album or “Credits” says so after about four seconds with “Retry” instead of waiting for half a minute.
- Albums from SoundCloud have covers on the page of an artist, and an album you have is recognized there also when its title ends with the number of the label.
- Another song put into a file of the collection no longer takes over the hearts, “Never” and the listens of the song that was there, and undoing an edit of tags keeps the identifiers of the artists.
- A track hidden while its album waits for Wi-Fi is not downloaded, and a live recording is no longer shown as one you have when only the studio version is in the collection.
- A typing error in one word of a long name no longer hides the artist or the album in the search of the collection.
- “Find and download” offers “Find “…”” for a text that is already typed. The menu sign of an album card is seen over a light cover, and the texts of empty screens stand in the middle.
- While a preview is being loaded, pause cancels it, and the buttons and swipes no longer switch the music that plays under it.
- A track in the queue that has just been downloaded loses the mark and the buttons of a track from the network at once.
- In the light theme the seek bar, ♥ and the other marks of “Now Playing” had a dark accent on its dark background. “Track info” names the user and the file of a track from Soulseek instead of a long code.

## [0.14.0] - 2026-12-14

### Added

- New tracks for the mixes and the radio are downloaded ahead and start at once, also without a network. This happens over unmetered Wi-Fi, on the charger or while the phone is idle, only when the app is not on the screen and no music plays; opening the app stops it immediately.
- A new track you have listened to twice is added to the collection without being downloaded again. “Add to the collection when played again” in “Recommendations” turns this off.
- “New music storage” (before “Network track cache”) in “Music on this phone” shows how many tracks are ready.
- The page of an artist has “More tracks”: tracks the catalogs do not list, found on the channels the downloaded ones came from, on the artist's own channels and in YouTube Music, SoundCloud and Bandcamp. From a channel that uploads all kinds of music only the tracks credited to the artist are taken, and those of a possible namesake stand apart. The search starts by itself when little is known about the artist, otherwise with “Find other tracks”.
- On a mobile network with “Wi-Fi only” on, a download asks at once: “Download now”, “Wait for Wi-Fi” or always over the mobile network. Before, it looked started and waited silently in “Downloads”. A touch on a waiting track asks again.
- “Share” in “Now Playing” and in the track menus sends a track to another person with this app. A track from YouTube, SoundCloud or Bandcamp goes as the page of the same copy. A file of your own goes as a Soulseek link while the collection is shared there; without it the button is pale and says what to turn on. The other phone takes the message through “Share” or pasted into the search and downloads that copy. A file can be downloaded while Pocket Music is open on your phone with Wi-Fi.
- Thumbs up and down in “Now Playing” for a track the app chose. Thumb down also starts the next track; the same thumb again takes the answer back.

### Changed

- “Why?” in “Now Playing” gave way to the thumbs; “Why this track” is in the menu.
- The search shows the sources by their signs with the number of results; a magnifier marks a source that still searches, a crossed cloud one that did not answer. A touch on a sign tells its name and state.
- A playlist or a mix among “Recently played” is a card of the same size as the albums.
- The search for new artists no longer waits for the next night when the phone had no Wi-Fi between three and six: it also runs by day while the app is closed.
- The radio takes tracks that are already on the phone first, when they fit the taste as well as the others.

### Fixed

- The app froze and was closed by the system when a search had found hundreds of copies and the list of tracks was open. Only the rows around the screen are built now, and the results are sorted and saved in the background.
- The chosen preset and output of the equalizer can be read while the equalizer is off.
- A touch on the artist, the title or the source in “Now Playing” and on the artist of an album is marked by a rectangle around the text instead of a large circle.
- Every pause and every change of the network started a pass over the covers of the whole collection while the app was in use. It now waits until the app is off the screen, and begins anew at most every six hours.
- A downloaded version that was not installed no longer gets in the way of a later one: it can be installed until the later one is downloaded, its notification opens the installation also while the app looks for updates, and “Download” always takes the newest version.

## [0.13.0] - 2026-12-13

### Changed

- A tile of “Continue” opens its album, playlist, generated list or radio page instead of playing at once. “Continue” on the page resumes from where it stopped, now for a generated list too. The queue and the radio of a track have no page and still play.

### Fixed

- The covers in “Continue” no longer blink every few seconds of playback: Home keeps its tiles when only the saved position changes, or their order.
- Scrolling Home while music plays no longer stutters every few seconds for the same reason.

## [0.12.0] - 2026-12-13

### Added

- The screens stand on a soft gradient instead of plain white or black: two colors of the cover that plays, or of the album or artist on the screen, melt into the theme from the top. It stays in place while the content scrolls and keeps every text readable in both themes. Without a cover, or with “Color from cover” off, it is a calm blue-violet.

### Changed

- Cards take the hue of the background under them, and the album page has no tinted box behind its header.
- The mini player follows the color of the cover with every track; before, it kept the first one until the theme changed.

### Fixed

- The first scroll of Home after the start no longer stutters: the shelves below the screen are built beforehand, while nothing moves.
- The clock and the icons of the status bar no longer stay dark on the dark theme after a slow first start.
- An icon button that is off, such as “Next” at the end of a queue, pales without a grey plate behind it.

## [0.11.1] - 2026-12-13

### Fixed

- At the end of an album or a queue without autoplay or repeat “Next” is off in “Now Playing”, the mini player, the car mode and the widget, and a swipe to the next track springs back; before, the button and the animation did nothing.
- A cover swiped away in “Now Playing” comes back with the next track.
- Tracks without a number, such as a single upload saved from YouTube, are numbered from 1 on the album page instead of showing 0; in an album with numbers they follow the numbered tracks.

## [0.11.0] - 2026-12-13

### Changed

- “About” shows the commit the app was built from beside the version instead of the internal build number; the diagnostics export has both.
- The settings look like the rest of the app: a short first screen of cards with the storage in use, “Wi-Fi only” and autoplay, and a page for each section. External services, the outbound journal and the licenses moved to “More > About”.
- The crossfade is set with a slider, the theme, the cover color and the language are in one sheet.

## [0.10.1] - 2026-12-13

### Fixed

- Home offers a new version again after the app was closed and opened; before, the card disappeared for up to six hours.
- When nothing newer was found, opening the app looks for a new version again after an hour instead of six.

## [0.10.0] - 2026-12-13

### Changed

- One “Wi-Fi only” for the downloads of every source instead of separate switches for SoundCloud, Bandcamp and Soulseek. It is in “Settings > Sources” and in “Downloads”. If any of the old switches was on, the common one is on after the update; Soulseek had its own on by default. A podcast episode that is being downloaded over mobile data now stops too when the switch is turned on.

## [0.9.0] - 2026-12-13

### Added

- Home offers a new version of the app in a card with “Download” or “Install”; “Later” hides it until the next version. The app also looks for a new version when it is opened over Wi-Fi, at most every six hours.

## [0.8.1] - 2026-12-13

### Fixed

- The time and the menu of a track in an online album stand on the same line as its title.

## [0.8.0] - 2026-12-13

### Added

- The app updates itself from its releases on GitHub: “App update” under “About” checks, downloads and offers the installation. Once a day over Wi-Fi it does so by itself and shows a notification; the switch “Download updates automatically” turns this off. You confirm every installation. The outbound journal lists each check.

## [0.7.0] - 2026-12-13

### Added

- English interface beside Russian, following the language chosen for the app or the system; “Language” in “Appearance” opens the system choice.
- Album and track menus can start a prefilled online search with “Find online” or “Find in other sources”.

- “Podcasts” in “Library” with RSS and OPML subscriptions, optional iTunes search, streaming, resumable downloads and per-show playback speed. Night refresh has its own opt-in. Episode progress stays separate from music history and goes only into encrypted backups.
- “Smooth transitions” in playback settings, off by default. The player can skip silence and choose the overlap from tempo and key. Ordered albums stay gapless. “Track info” shows the known tempo and key.
- Internet radio in “Library > Radio”: stations from Radio Browser, favourites, recent stations, adding by link, and “Add to Wishlist” for the song on air.
- “Sound analysis” under “Recommendations”: models downloaded by a press describe every recording on the phone with its tempo, mood, voice, styles and a vector for similar sound. “Track info” shows the result, and the tempo rules of smart playlists use it. The results stay on the phone and in the encrypted part of a backup. The download is switched off in this build until the licence of the models is confirmed.
- Recommendations by the sound, for the tracks “Sound analysis” has described; the others, and a phone without the models, go on by the earlier rules:
  - the taste is divided at night into 4 to 24 facets of liked tracks that sound alike, with one or two styles as a name and a weight for the time, the kind of day and the output;
  - “Mixes” are made of the facets, one for each, and keep their numbers while a facet stays; the first ones say “Mixes are now built by sound”;
  - “My Radio” keeps every facet near its share: one that weighs more than 5 % has a track among every 20;
  - the radio of a track, an album, a playlist or an artist finds tracks that sound like it, also of artists without a known connection, and moves to what was finished or got a ♥ in the session;
  - tracks that sound like refused ones (“Less like this”, “Never”, early skips of recommendations) sink, also of other artists;
  - “Why?” names the loved track the recommended one sounds like and opens it.
- Chips “Calm”, “Energetic”, “Sad”, “Dance”, “Focus” and “Running” on Home and in “My Radio” start the radio with fitting tracks only; a second touch takes the mood off without stopping the music.
- “Vocals” in the settings “Recommendations”: any tracks, only with a voice or only instrumental.
- “Weekly Discoveries” by sound: with a sound model on the phone, tracks of the collection that sound like the last 28 days come first, also by artists without connections. “Available to download” compares up to 100 candidates by a fragment of up to 45 s of each, at night on Wi-Fi, at most 300 searches a week, under the same switch ““Discoveries” candidates”. Fragments are never kept. Without a model both work as before.
- “Mood of the week” on Mondays: 25 tracks of the mood that prevailed in the week, with a name such as “Slow evenings · post-rock”.
- “Right now” every four hours: 30 tracks you usually listen to at this time of workdays or weekends.
- Mixes and the other generated lists go from track to track with small changes of energy and tempo once the sound is analyzed.
- “Crossfade” from 1 to 12 s in “Playback” (albums in order stay gapless) and “Soft pause and seek”.
- A resizable home screen widget with playback controls, resume from the saved position and a ♥ button in the larger layout.
- Smart playlists with live rule previews, daily random selections and “Save as copy”. Playlist folders support playback, shuffle and undo after deletion. Backups keep the rules and folders. M3U8 skips smart playlists that use listening history.
- “Car mode” on the phone with large controls, “Continue”, “My Radio” and up to four Library pins. Optional Bluetooth recognition opens the controls for confirmed cars and gives them a separate equalizer profile.
- Ten-band equalizer with presets and a setting of its own for each output, in “Playback” and in the menu of “Now Playing”.
- Swipe up from the mini player to open “Now Playing”, with one cover moving between the mini player, the player and full-screen lyrics.
- “VK · Data archive” imports saved tracks and playlists offline from the official VK archive and can add missing tracks to “Wishlist”.
- “Recaps” on Home and in “Statistics”: on the first of a month the month before with minutes, top artists, albums and tracks, “First heard” and a playlist of 25 tracks, and from 1 December “My <year>” with ten cards and a playlist of 100 tracks, renewed every day until the new year. Everything is counted on the phone; recaps go only into the encrypted part of a backup.
- “Share image” draws a card of “Recaps” as a picture and opens the system share sheet, only by a press.
- Tracks from the network in “My Radio”, in the radios by a track, an artist, an album or a playlist, and in “Mixes”. They play by a stream from YouTube Music:
  - at least half of the new tracks by the slider “Familiar and new” come from outside the collection; at 0 % there are none. At night, on Wi-Fi, ““Discoveries” candidates” looks for them by the names of artists outside the collection, at most 100 searches a night. Starting a radio sends nothing;
  - such a track has a cloud, ♥ and “Download” in mixes, in the queue and in “Now Playing”. ♥ keeps it: a track played whole comes into the collection without another download, with its listens and reactions;
  - without a network the music goes on with the collection, and the rows say “Needs network”;
  - “New from the network” in “Recommendations” and “External services”: Wi-Fi and mobile, only Wi-Fi or off;
  - “Network track cache” from 250 MB to 2 GB, 500 MB by default, counted in “Cache” and cleared with it;
  - Android Auto shows them as “Online”, and “What the app sent” lists “Network track stream”, one record for each track.
- Android Auto: “Home” with “Continue”, “My Radio” and the generated lists, “Playlists” and “Library”, covers, “Play” and “Shuffle” for a list, and ♥, shuffle and repeat beside the transport. Voice requests and search look only in the collection and send nothing. Other apps still control only the transport. The README tells how to switch on “Unknown sources”.

### Changed

- A track from the network starts sooner, and the player says “Loading” until it sounds.

### Fixed

- “Other source” searches for the failed download and marks its copy “failed to download” when it appears in the results.
- Online track rows mark collection copies with a circled check beside the duration. Owned albums in the discography show the same check and their format.
- Smart playlist templates and “Add rule” stand out against the sheet in both themes.
- “Car mode” shows the current cover or an album placeholder below the tiles in portrait and beside them in landscape.
- “Mixes” no longer come out with one or two tracks: a mix holds at least 15, and an artist without connections joins the nearest mix instead of getting one of its own.
- Audio analysis of FLAC takes the sound the system has decoded already as it is, without sending every packet through a codec again.
- “Sound analysis” of a track that was measured before decodes only the parts the models hear, not the whole file.
- The app no longer quits when an online search runs during the first scan of the collection while music plays.
- The widget buttons work again after the app was force-stopped and its process restarted.
- A Shazam link opens the recording of its song ID, not another track.
- An Apple Music album link and the album it opens no longer read artist catalogs.
- Playlist `.m3u8` files keep tracks whose files are still being found after a restore.
- Crossfade starts on time and lasts the chosen length.
- “Car mode” in settings shows the switch off with the hint after the nearby devices permission is revoked.
- “Other source” of a track from a link searches under “Tracks”.
- The first start no longer fails reading the search history before the database is ready.

## [0.5.0] - 2026-12-12

### Added

- Home shows “My Radio”, fixed shelves for generated lists and radio by favorite artists.
- Open “From Spotify / YouTube Music” from “Artists” or the transfer result to browse transferred artists and channels offline. Follow individual artists in “New Releases only” or remove entries and undo the removal with “Undo”.
- Recommendation core computed on the phone: the taste from finished tracks, skips, ♥, playlists and reactions with decay, a graph of artists, a repeatable ranking without popularity, filters, a 4-hour cooldown and simple variety.
- Reactions “Less like this” and “Never play” (a track, an artist or a style) in the menus, and “More like this” and “Not now” in “Why this track”; every reaction has “Undo”.
- “Why?” in Now Playing and ⓘ in generated lists show the saved reason of a recommendation.
- “Don't count this session” on Home and in Now Playing: the listens do not change the taste until playback stops or 2 hours pass without music, and the history marks them “Not counted”.
- “Don't count in recommendations” for a playlist.
- Settings section “Recommendations”: the slider between familiar and new (also in the Home menu), versions, languages (by the release in MusicBrainz, otherwise by the letters of the tags) and years to offer, the list “Never play” and “Reset profile”.
- “Similar artists” on the artist page with the reason for each.
- Daily update of similar artists from ListenBrainz and MusicBrainz on unmetered Wi-Fi, by MusicBrainz ID only, with the switch “Similar artists and new releases” under external services and a record in the outbound journal.
- Local journal of shown recommendations with weekly measures and a comparison with a simple baseline; it goes only into the encrypted part of a backup.
- Shared and pasted music links from Spotify, Apple Music, Deezer, Yandex Music and Shazam open track search, an online album or an artist discography. The outbound journal lists each public lookup. YouTube Music artist links open the discography.
- Recording matching recognizes more derivative versions, including tributes, demos and piano versions. Soulseek and music link queries omit edition suffixes.
- “Statistics” on Home shows listening totals, top tens and recommendation metrics.
- “Mixes” in the library: daily “Mix 1-6” and “On Repeat”, “Liked mix” on Wednesdays, “New Releases” on Fridays, “Forgotten favorites” on Sundays and “Weekly Discoveries” on Mondays, made on the phone at night by its own time zone. Each track has its reason; an edition does not change until the next one, can be saved as a playlist, and the previous one stays open to look at.
- “New Releases” shows new releases of followed and loved artists and of those close to them, also before they are downloaded: “Download release” takes the original edition, “Listen to a preview” looks for a copy on the touch. The common feed of new releases of ListenBrainz is the same request for everybody and is filtered on the phone.
- “Available to download” under “Weekly Discoveries”: up to ten artists and releases outside the collection with a copy found at night on Wi-Fi in YouTube Music, Bandcamp or SoundCloud, at most 30 requests a week, under the new switch ““Discoveries” candidates”.
- “My Radio”, a radio of a track, an artist, an album or a playlist, and “Smart shuffle”, which puts fitting tracks of the collection between those of a list and marks them. They need no network.
- “Autoplay” in the queue goes on with similar tracks after its end; “Move up” or a drag keeps one of them. Settings have a default for new queues, off at first.
- “Upgrade trial” under “Storage > Upgrades”: after a separate consent the app looks for better copies of a confirmed list of downloaded tracks in YouTube Music, only while charging on an unmetered network, at most 5 tracks and 50 MB a day, gives way to the owner's downloads, and reports the gain, the traffic, the download speed and the decision about each route. It becomes available once the copy check is calibrated.
- “Find better on Soulseek” in “Track info” and “Soulseek marks”: marked tracks are searched while the Soulseek client is connected for another reason, found copies wait in “Needs review” and are downloaded only by a press; the searches switch off when they find almost nothing.
- The outbound journal names “Upgrading copies” and “Soulseek wishlist”, each with its own consent.
- “Recheck at night” in “Wishlist”: after a separate consent the app searches copies for the wishlist at night, only while charging on an unmetered network without music, within a daily limit (5 items and 50 MB, or 20 items and 250 MB). Sure copies are downloaded with the label “Recheck”, the others wait for your choice.
- Modes “Any copy” and “Better copy” for a track in “Wishlist”, and “None of these fit” for the offered copies.

### Removed

- Telegram as a music source. Upgrading removes the local session, channel settings, feed and unfinished transfers. Downloaded music, its provenance and completed download history stay on the phone. Backups from 0.4.0 still restore.

### Fixed

- Cyrillic and Latin credits for one artist share a library row. The library separates tentative matches when MusicBrainz identifies different artists.
- “Collection” and “Find and download” keep separate type filters.
- MP3 bitrate reflects the file average. The next scan corrects previously indexed MP3s without changing the files.
- YouTube Music search and catalog failures appear in diagnostics with a repeat count and no search text or names.
- YouTube Music discography cards use cached release thumbnails and align their titles with the full-width covers.
- “Recently played” skips empty subtitles. “Library health” no longer leaves a blank strip above the report.
- Playback stays paused when browsing the library and opening an album.
- Album pages stop redrawing after scrolling stops with playback paused.

## [0.4.0] - 2026-12-12

### Added

- Telegram source under the owner's account: sign-in with the app's api_id and api_hash, code and two-step password; the session encrypted on the phone and left out of backups; “My channels” with the feed of selected channels (“owned”, “new”, background refresh every 6 h), search in a channel and in “Find and download” (global search behind its own switch, partial results marked), downloads in parts that resume, renew expired file references and import channel ZIPs as albums; careful mode with a rate limit and saved FLOOD_WAIT terms; Telegram operations in the outbound list and journal.
- Soulseek account settings, peer-folder search and MusicBrainz album matching, resumable downloads with peer status, and optional Wi-Fi collection sharing.
- Tracks of an online album can be played and downloaded one by one.
- Bandcamp search, artist and label discographies, previews and MP3 128 downloads, with browser links for free archives.
- Bandcamp archive provenance and a format hint for ZIPs containing only unsupported audio.
- Import of Spotify, YouTube Music and plain track-list exports into playlists, hearts, listening history and the wishlist, without a network request.
- SoundCloud source: search of tracks, albums, playlists and accounts in “Find and download”, account pages, previews of HLS streams, downloads of the best free stream (never the original or a Go+ snippet), its own reasons, provenance, and a switch with Wi-Fi only and state in “Sources”.
- Album artwork refresh with larger Cover Art Archive images, a YouTube Music fallback, and provenance that protects covers supplied by the owner.
- Album details show artwork from another edition and offer a larger matching cover when one is already available.
- On-device loudness, true peak, Chromaprint and frequency-band analysis, calculated track and album ReplayGain, and optional AcoustID verification of downloads.
- Lyrics from tags and LRCLIB with a full-screen lyrics view for any track, credits from MusicBrainz and the playlists of a track in “Track info”, search by lyric lines (“In lyrics”, chip “Lyrics”), and an LRCLIB switch under external services.
- Federated “Find and download”: one card per recording across sources, a state for every source, other copies with their facts, filters, and the reason of “A better copy exists”.
- The outbound journal records artwork requests made for restored search results as “Images of saved results”.
- Discography of artists without MusicBrainz from several catalogs, album candidates from every source, and “Album source priority” in “Sources”.
- Placeholder pictures for albums without a cover, artists without a picture and playlists without a cover, also in Now Playing and on the lock screen. Artists without a photo get one of six colors based on their identity.
- Replacing a track's file with another copy keeps the track, its history and ♥; a whole album switches at once or not at all, copies waiting for a decision appear under “Needs review”, and the previous copy stays in the trash for 30 days with “Restore previous”.
- A download can fetch a better copy for a track already in the library: the row reads “Better copy for: ...”, the copy replaces the track's file through the replacement journal instead of adding a track, ends “Already this copy” when the bytes are the same, stops without contacting the source when the track's file changed or the track was removed, and continues after a restart from the checked file.
- “Library health” under storage settings: counts of tracks without tags, albums without covers, possible duplicates, broken files, suspected upscales, files below the quality target, unsupported formats and missing lyrics, with fixes, batch cover and lyrics searches, and “Undo” for every destructive action.
- “Find a better copy” for tracks and albums with its own sheet, checked replacement and reasons in “Needs review” with “Listen to the new one”.
- Shared files that improve tracks already in the library wait for “Replace with better copies” or “Add as new”.
- “Complete album” downloads the missing tracks of an album from its discography.
- “Tags in a legacy encoding” in “Library health” with “Fix tags” and “Undo”.
- Possible duplicates by fingerprint and duration, with a group sheet to keep one copy (playlists, plays and ♥ move to it) or mark the tracks as different.
- “Edit tags” for a track and an album, including an embedded cover; the file follows the folder template and “Undo” restores the previous tags and place.
- Track details show measured bitrate. Copy verification compares complete files on the phone and keeps replacement candidates in “Needs review” pending calibration. A replacement recalculates loudness and keeps synced lyrics aligned to the playing file.
- “Diagnostics” in Settings lists the latest ends of the app (reason, code or signal, time) and shares the log archive with “Share log”. The log keeps unhandled .NET and Java exceptions with their full stack and thread, written before the process ends, and on every start the earlier exits Android recorded, with the native crash or ANR trace. The whole log stays within 4 MB and never leaves the phone by itself.

### Fixed

- Restored network search results load visible covers and artist photos from their saved addresses without repeating the search. Offline, uncached pictures show placeholders and load when the network returns.
- An artist's discography shows the releases of YouTube Music when MusicBrainz is unavailable or does not know the artist, without repeating them as chips.
- The app no longer closes seconds after start on MP3 files with a Xing/Info frame: the analysis read the codec input buffer after handing it to the codec. A file whose decode was running when the process died is no longer taken again by itself: it shows “Analysis interrupted: the app closed” and only “Check again” retries it. A download or file replacement interrupted the same way ends “Check interrupted: the app closed”, keeps the downloaded file and checks it again only on “Retry”.
- Never download YouTube “stable volume” (`-drc`) formats, also for downloads queued before the update and for repairs; a video with only such audio ends “No regular audio stream”.
- Preserve seek indexes in downloaded WebM audio and repair older damaged copies from their recorded source while keeping the library track.
- A downloaded better copy that the copy check sends to “Needs review” no longer looks failed or stays “Replacing the file”: the row reads “Awaiting review” with the reason and opens the review, a copy of another recording ends “Different recording, not replaced” and leaves staging, and the owner's “Replace” or “Keep as is” shows on the row as “Replaced” or “Kept the previous file”.
- Keep the saved queue position when a damaged WebM cannot play, and retain source album years for new WebM downloads.
- Swipe down to collapse Now Playing or dismiss a player sheet whose content is at the top.
- Fixed a backward jump when scrolling through an artist's albums.
- Made list rows and cards respond across their full bounds, with context menus on recent album cards and search album shelves.
- Kept album metadata when rescanning repaired WebM downloads and restored editions split by the previous repair.
- Showed Home placeholders during startup and kept recently added cards in place while a touch is in progress.
- Kept related albums under their own heading and removed the repeated album track count and duration.
- Reworked interface punctuation and used a design-system icon for selected chips.
- Home and Library use the same recently added album list rules, including albums whose files are temporarily missing.

## [0.3.0] - 2026-12-10

### Added

- Bundled yt-dlp runtime with signed updates, version retention, rollback and yt-dlp settings under Sources.
- Outbound privacy controls, a 30-day journal of what the app sent, encrypted source credentials and diagnostic redaction.
- “Downloads” tab: downloads of tracks, albums and playlists in the background with pause, retry, Wi-Fi only and a notification.
- Downloads from shared or pasted links, ordered YouTube Music albums and playlists, original audio quality and source details, and a YouTube switch with daily source health.
- MusicBrainz identification of imported tracks, covers from Cover Art Archive, and the enrichment state in track details.
- “Find and download” in search: YouTube Music results with downloads, a short preview of a track and the wishlist.
- Artist discographies with MusicBrainz edition selection, collection marks, and confirmed batch downloads with a stored result.
- Album and track wishes with on-demand copy searches, bulk downloads of confirmed matches and undo for removal.

### Changed

- Pocket Music asks for its own folder only instead of all-files access.

- Four tabs in the bottom bar: “Downloads” follows “Library”.

### Fixed

- Album favorites show a filled accent heart.
- The queue summary has room above its actions.
- Favorites puts the selection action in its page menu.

## [0.2.0] - 2026-12-10

### Added

- Tabs Home, Search and Library, a mini player and the first-run steps: access to files, finding music on the phone, restore from a backup.
- Now Playing with synced and plain lyrics (follow the current line, tap a line to seek, share up to five lines), sleep timer and sound output choice.
- Play queue: history and upcoming tracks, reordering, removing, saving as a playlist.
- Background playback with a notification, headset and Bluetooth controls, volume leveling (ReplayGain) and a preamp.
- Home with Continue, Recently added and Favorites; Favorites (♥) for tracks and albums; Continue positions per album, playlist and queue; listening journal.
- Library of artists, albums, tracks, playlists and folders: artist and album pages, editable playlists, pinned items, sorting, filters, searchable lists and batch selection.
- Collection search over artists, albums, tracks, playlists and folders: transliteration, keyboard layout fix, word forms, typos, recent searches and on-device voice input.
- Collection folder `Music/PocketMusic` with `Library` and `Inbox`, access screen, library scanning with progress, hidden tracks and trash for 30 days.
- A compilation without album artist and compilation flag (many artists, one album) is one "Various Artists" album.
- Import through "Share" and "Add files", ZIP archives, and moving or copying found folders on the first launch.
- Daily backup in two parts (the private part can be switched off or protected by a password), restore, playlists as M3U8 files and recovery after a crash.
- Settings for playback, storage, backups, appearance (theme, cover accent) and licenses, local diagnostics export.
- Light and dark themes with artwork accents and accessible music controls.

### Changed

- Pocket Music requires Android 14 or newer (was 12).
- App data is excluded from cloud backup and device transfer.

## [0.1.0] - 2026-12-09

### Added

- Project skeleton: Avalonia app for Android 12+ with an empty main screen, light and dark theme following the system.
- Build, tests and release tagging on GitHub Actions.

[0.11.0]: https://github.com/tsarev-is/PocketMusic/releases/tag/v0.11.0
[0.10.1]: https://github.com/tsarev-is/PocketMusic/releases/tag/v0.10.1
[0.10.0]: https://github.com/tsarev-is/PocketMusic/releases/tag/v0.10.0
[0.9.0]: https://github.com/tsarev-is/PocketMusic/releases/tag/v0.9.0
[0.8.1]: https://github.com/tsarev-is/PocketMusic/releases/tag/v0.8.1
[0.8.0]: https://github.com/tsarev-is/PocketMusic/releases/tag/v0.8.0
[0.7.0]: https://github.com/tsarev-is/PocketMusic/releases/tag/v0.7.0
[0.5.0]: https://github.com/tsarev-is/PocketMusic/releases/tag/v0.5.0
[0.4.0]: https://github.com/tsarev-is/PocketMusic/releases/tag/v0.4.0
[0.3.0]: https://github.com/tsarev-is/PocketMusic/releases/tag/v0.3.0
[0.2.0]: https://github.com/tsarev-is/PocketMusic/releases/tag/v0.2.0
[0.1.0]: https://github.com/tsarev-is/PocketMusic/releases/tag/v0.1.0
