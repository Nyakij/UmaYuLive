namespace Gallop.Live
{
    /// <summary>
    /// Render layers reserved for the CUTT MultiCamera banks. A stage object whose authored
    /// <c>objectList</c> key names a bank (<c>MultiCameraIndex &gt;= 0</c>) belongs to that bank only:
    /// the object moves onto the bank's layer, the bank camera always renders its own bank layer, and
    /// the main camera renders that layer only while the bank is driving the frame. Layer indices
    /// 28..31 are the only layers this project leaves unnamed, and the stage prefabs shipped here
    /// author 0 / 8 / 12 / 25, so a bank layer never collides with a mesh that already renders.
    /// </summary>
    public static class MultiCameraBankLayers
    {
        /// <summary>Layer index of the first MultiCamera bank (TagManager "MultiCameraBank0").</summary>
        public const int FirstBankLayer = 28;

        /// <summary>Number of bank layers, matching the authored <c>multiCameraSettings.cameraNum</c>.</summary>
        public const int BankCount = 4;

        /// <summary>Every bank layer at once.</summary>
        public const int AllBankMask = ((1 << BankCount) - 1) << FirstBankLayer;

        /// <summary>Bank layer of an authored <c>MultiCameraIndex</c>, or -1 for "all cameras".</summary>
        public static int LayerForBank(int bank)
        {
            return bank >= 0 && bank < BankCount ? FirstBankLayer + bank : -1;
        }

        /// <summary>Culling-mask bits of one bank layer (0 for "all cameras").</summary>
        public static int MaskForBank(int bank)
        {
            int layer = LayerForBank(bank);
            return layer >= 0 ? 1 << layer : 0;
        }

        /// <summary>Removes every bank layer from a culling mask, leaving the shared stage layers.</summary>
        public static int WithoutBankLayers(int mask)
        {
            return mask & ~AllBankMask;
        }
    }
}
