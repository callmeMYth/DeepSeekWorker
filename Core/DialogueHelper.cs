using StardewValley;
using StardewValley.Menus;

namespace DeepSeekWorker.Core;

/// <summary>
/// Reliable background-safe DialogueBox responder that works 100% identically whether the AI game window
/// is focused in foreground OR minimized/unfocused in the background!
/// Root cause fixed: Stardew's DialogueBox.receiveLeftClick(x, y) ignores (x, y) for question dialogs and
/// reads `db.selectedResponse` (normally updated by mouse hover, which stays -1 when unfocused!).
/// Setting `db.selectedResponse` and calling `performHoverAction` before `receiveLeftClick` fixes all
/// background "Leave the mine?", "Go to sleep?", Blacksmith, and cutscene dialogs cleanly!
/// </summary>
public static class DialogueHelper
{
    public static bool TrySelectFirstOption(DialogueBox db) => TrySelectOption(db, 0);

    public static bool TrySelectLastOption(DialogueBox db)
    {
        if (db == null || !db.isQuestion)
            return false;
        int count = db.responses?.Length ?? db.responseCC?.Count ?? 0;
        if (count <= 0)
        {
            db.closeDialogue();
            return true;
        }
        return TrySelectOption(db, count - 1);
    }

    public static bool TrySelectOption(DialogueBox db, int optionIndex)
    {
        if (db == null || !db.isQuestion)
            return false;

        // Wait briefly while the box is still animating open or inside its initial safety timer
        if (db.transitioning || db.safetyTimer > 0)
            return false;

        int count = db.responses?.Length ?? 0;
        if (count == 0)
        {
            db.closeDialogue();
            return true;
        }

        int idx = Math.Clamp(optionIndex, 0, count - 1);

        int cx = db.x + db.width / 2;
        int cy = db.y + db.height / 2;
        if (db.responseCC != null && idx < db.responseCC.Count && db.responseCC[idx] != null)
        {
            cx = db.responseCC[idx].bounds.Center.X;
            cy = db.responseCC[idx].bounds.Center.Y;
            db.performHoverAction(cx, cy);
        }

        // CRITICAL for unfocused background windows: explicitly lock selectedResponse right before native click!
        db.selectedResponse = idx;
        db.receiveLeftClick(cx, cy, playSound: false);

        // Fallback safeguard: if native click still left the exact same question dialog open (e.g. responseCC uninitialized),
        // dispatch through the exact native location/event answer path!
        if (ReferenceEquals(Game1.activeClickableMenu, db) && db.isQuestion && !db.transitioning)
        {
            Response chosen = db.responses![idx];
            if (Game1.eventUp && Game1.CurrentEvent != null)
            {
                db.selectedResponse = idx;
                db.receiveKeyPress(Microsoft.Xna.Framework.Input.Keys.Enter);
            }
            else if (Game1.currentLocation != null)
            {
                db.closeDialogue();
                Game1.currentLocation.answerDialogue(chosen);
            }
        }

        return true;
    }

    public static bool TryAdvanceTextDialogue(DialogueBox db)
    {
        if (db == null || db.isQuestion)
            return false;

        if (db.transitioning || db.safetyTimer > 0)
            return false;

        db.receiveLeftClick(db.x + db.width / 2, db.y + db.height / 2, playSound: false);
        return true;
    }
}
