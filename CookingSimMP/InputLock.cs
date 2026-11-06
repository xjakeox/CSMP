using System;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CookingSimMP
{
    // Frees the mouse and blocks the game's clicks while a CSMP window or menu is open, and puts the game's input
    // back the way it was afterwards. Moved out of ConnectWindows in v0.13 so the CSMP menu can use it too.
    internal sealed class InputLock
    {
        private bool _held;
        private bool _savedLocked;
        private bool _savedCursorLocked;
        private bool _savedCursorVisible;
        private string _savedScene;           // Scene the input state above belongs to.

        public bool Held => _held;

        public void Hold()
        {
            if (_held)
                return;
            _held = true;
            _savedCursorLocked = Cursor.lockState == CursorLockMode.Locked;
            _savedCursorVisible = Cursor.visible;
            _savedScene = SceneManager.GetActiveScene().name;
            try
            {
                KitchenInputService input = KitchenInput();
                if (input != null)
                {
                    _savedLocked = input.IsLocked;
                    input.IsLocked = true;
                    input.SetCursor(locked: false, visible: true);
                }
            }
            catch (Exception)
            {
                // No kitchen loaded (main menu); the cursor is already free there.
            }
            FreeCursor();
        }

        // The game re-locks the cursor on its own (focus changes, windows closing); call this every frame while held.
        public static void FreeCursor()
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        public void Release()
        {
            if (!_held)
                return;
            _held = false;
            // v0.11.4: the window outlived its scene (the host left, so this copy went back to the main menu while
            // "Lost connection" was open). The saved kitchen state would lock the cursor in the menu, and the old
            // kitchen's input service may still answer, so leave the cursor free and the new scene's input alone.
            if (SceneManager.GetActiveScene().name != _savedScene)
            {
                FreeCursor();
                return;
            }
            try
            {
                KitchenInputService input = KitchenInput();
                if (input != null)
                {
                    input.IsLocked = _savedLocked;
                    input.SetCursor(_savedCursorLocked, _savedCursorVisible);
                    return;
                }
            }
            catch (Exception)
            {
                // Fall through and restore the cursor directly.
            }
            Cursor.lockState = _savedCursorLocked ? CursorLockMode.Locked : CursorLockMode.None;
            Cursor.visible = _savedCursorVisible;
        }

        private static KitchenInputService KitchenInput() => Game.KitchenServices?.KitchenInput as KitchenInputService;
    }
}
