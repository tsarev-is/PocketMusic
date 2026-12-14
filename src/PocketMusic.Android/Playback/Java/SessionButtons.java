package com.pocketmusic.playback;

import android.os.Bundle;
import androidx.media3.common.Player;
import androidx.media3.session.CommandButton;
import androidx.media3.session.MediaSession;
import androidx.media3.session.SessionCommand;
import java.util.Arrays;
import java.util.Collections;

/**
 * The buttons beside the transport: the heart, shuffle and repeat. They are session commands, because Media3 shows only those in the
 * platform session that Android Auto reads.
 */
public final class SessionButtons {
    public static final String FAVORITE = "com.pocketmusic.playback.FAVORITE";
    public static final String SHUFFLE = "com.pocketmusic.playback.SHUFFLE";
    public static final String REPEAT = "com.pocketmusic.playback.REPEAT";

    private SessionButtons() {}

    public static void clear(MediaSession session) {
        session.setMediaButtonPreferences(Collections.emptyList());
    }

    public static void show(MediaSession session, boolean canLike, boolean liked, String likeName, boolean shuffle, String shuffleName,
            int repeat, String repeatName) {
        int repeatIcon = repeat == Player.REPEAT_MODE_ONE ? CommandButton.ICON_REPEAT_ONE
                : repeat == Player.REPEAT_MODE_ALL ? CommandButton.ICON_REPEAT_ALL : CommandButton.ICON_REPEAT_OFF;
        session.setMediaButtonPreferences(Arrays.asList(
                button(liked ? CommandButton.ICON_HEART_FILLED : CommandButton.ICON_HEART_UNFILLED, FAVORITE, likeName, canLike),
                button(shuffle ? CommandButton.ICON_SHUFFLE_ON : CommandButton.ICON_SHUFFLE_OFF, SHUFFLE, shuffleName, true),
                button(repeatIcon, REPEAT, repeatName, true)));
    }

    public static void episode(MediaSession session, String backName, String forwardName) {
        session.setMediaButtonPreferences(Arrays.asList(
                new CommandButton.Builder(CommandButton.ICON_SKIP_BACK_15).setPlayerCommand(Player.COMMAND_SEEK_TO_PREVIOUS)
                        .setDisplayName(backName).setSlots(CommandButton.SLOT_BACK).build(),
                new CommandButton.Builder(CommandButton.ICON_SKIP_FORWARD_30).setPlayerCommand(Player.COMMAND_SEEK_TO_NEXT)
                        .setDisplayName(forwardName).setSlots(CommandButton.SLOT_FORWARD).build()));
    }

    private static CommandButton button(int icon, String action, String name, boolean enabled) {
        // The overflow slot keeps «previous» and «next» where they are.
        return new CommandButton.Builder(icon).setSessionCommand(new SessionCommand(action, Bundle.EMPTY)).setDisplayName(name)
                .setEnabled(enabled).setSlots(CommandButton.SLOT_OVERFLOW).build();
    }
}
