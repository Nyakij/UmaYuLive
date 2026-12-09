using System;
using UnityEngine;

namespace Gallop.Live.Cutt
{
    /// <summary>
    /// Authored cloth tracks of the official Live 3D worksheets. Both were missing from this
    /// reconstruction and left the hair/tail completely still on the songs that author them:
    ///
    /// * <c>charaWind</c> — one key list per formation slot; a key switches the cloth wind on/off and
    ///   carries the full <see cref="Gallop.CySpringWindParam"/> that drives it.
    /// * <c>charaMotionNoiseKeys</c> — one key list for the whole cast; a key carries the per-slot
    ///   cloth gravity multiplier plus the character-motion noise settings.
    ///
    /// Field names, types and order are the ones the shipped CUTT assets serialise (audited
    /// byte-exactly against songs 1048, 1058, 1181, 1193 and 1156), because Unity binds a
    /// <c>ScriptableObject</c>'s fields by name: a renamed field simply never receives data.
    /// </summary>
    [Serializable]
    public class LiveTimelineKeyCharaWind : LiveTimelineKey
    {
        public override LiveTimelineKeyDataType dataType => LiveTimelineKeyDataType.CharaWind;

        /// <summary>Switches the cloth wind on for the slot this key belongs to.</summary>
        public bool IsEnableWind;

        /// <summary>
        /// Wind shape authored for this key: cycles, sweep angles, parts mask, per-part power scale
        /// (<c>[Head, Body, Tail]</c>), direction and whether that direction is character-local.
        /// </summary>
        public Gallop.CySpringWindParam WindParam;
    }

    [Serializable]
    public class LiveTimelineKeyCharaWindDataList : LiveTimelineKeyDataListTemplate<LiveTimelineKeyCharaWind>
    {
    }

    [Serializable]
    public class LiveTimelineCharaWindData
    {
        /// <summary>Number of authored formation slots (center, left1/right1, left2/right2, place06-20).</summary>
        public const int SLOT_COUNT = 20;

        public LiveTimelineKeyCharaWindDataList centerKeys;
        public LiveTimelineKeyCharaWindDataList left1Keys;
        public LiveTimelineKeyCharaWindDataList right1Keys;
        public LiveTimelineKeyCharaWindDataList left2Keys;
        public LiveTimelineKeyCharaWindDataList right2Keys;
        public LiveTimelineKeyCharaWindDataList place06Keys;
        public LiveTimelineKeyCharaWindDataList place07Keys;
        public LiveTimelineKeyCharaWindDataList place08Keys;
        public LiveTimelineKeyCharaWindDataList place09Keys;
        public LiveTimelineKeyCharaWindDataList place10Keys;
        public LiveTimelineKeyCharaWindDataList place11Keys;
        public LiveTimelineKeyCharaWindDataList place12Keys;
        public LiveTimelineKeyCharaWindDataList place13Keys;
        public LiveTimelineKeyCharaWindDataList place14Keys;
        public LiveTimelineKeyCharaWindDataList place15Keys;
        public LiveTimelineKeyCharaWindDataList place16Keys;
        public LiveTimelineKeyCharaWindDataList place17Keys;
        public LiveTimelineKeyCharaWindDataList place18Keys;
        public LiveTimelineKeyCharaWindDataList place19Keys;
        public LiveTimelineKeyCharaWindDataList place20Keys;

        private LiveTimelineKeyCharaWindDataList[] _slotLists;

        /// <summary>
        /// Wind track of one formation slot. The slot order is the serialized order and matches the
        /// formation-offset track: 0 = center, 1 = left1, 2 = right1, 3 = left2, 4 = right2 and
        /// 5..19 = place06..place20. A song that does not use a slot still ships one silent key at
        /// frame 0, so an unused slot returns a list whose only key has wind off.
        /// </summary>
        public LiveTimelineKeyCharaWindDataList GetSlotList(int slotIndex)
        {
            if (slotIndex < 0 || slotIndex >= SLOT_COUNT)
                return null;

            if (_slotLists == null)
            {
                _slotLists = new[]
                {
                    centerKeys,
                    left1Keys,
                    right1Keys,
                    left2Keys,
                    right2Keys,
                    place06Keys,
                    place07Keys,
                    place08Keys,
                    place09Keys,
                    place10Keys,
                    place11Keys,
                    place12Keys,
                    place13Keys,
                    place14Keys,
                    place15Keys,
                    place16Keys,
                    place17Keys,
                    place18Keys,
                    place19Keys,
                    place20Keys,
                };
            }

            return _slotLists[slotIndex];
        }
    }

    [Serializable]
    public class LiveTimelineKeyCharaMotionNoise : LiveTimelineKey
    {
        public override LiveTimelineKeyDataType dataType => LiveTimelineKeyDataType.CharaMotionNoise;

        /// <summary>Per-slot cloth gravity multiplier of the <c>cySpringGravityScaleType</c> axis.</summary>
        public float[] cySpringGravityScale;

        /// <summary>
        /// <c>0</c> = default, i.e. <see cref="cySpringGravityScale"/> covers the whole character;
        /// <c>2</c> = <see cref="cySpringGravityScale"/> covers only the cloth chains rooted at
        /// <see cref="cySpringGravityScaleBoneName"/> (Song <c>#1006</c> scales <c>Sp_Hi_CSkirt</c>
        /// alone, which is what makes the skirt float without lifting the rest of the cast).
        /// </summary>
        public int[] cySpringGravityScaleType;

        /// <summary>Root bone prefix targeted when <see cref="cySpringGravityScaleType"/> is <c>2</c>.</summary>
        public string[] cySpringGravityScaleBoneName;

        /// <summary>Per-slot skirt controller enable; empty when the song does not author it.</summary>
        public bool[] EnableCySpringSkirtArray;

        /// <summary>Per-slot tail cloth enable; empty when the song does not author it.</summary>
        public bool[] EnableCySpringTailArray;

        /// <summary>Authored sign flag of the character-motion noise; unused by the cloth pipeline.</summary>
        public bool isNegativeCheck;

        /// <summary>
        /// Per-slot knee collider radius <b>offset</b>. The shipped keys carry fractions of a
        /// millimetre (Song <c>#1006</c>: <c>-0.02</c>) against an authored radius of a few
        /// centimetres, so the value only makes sense added to the <c>SkirtParamDataAsset</c> value.
        /// </summary>
        public float[] cySpringExpressionKneeCollisionRadius;

        /// <summary>Per-slot ankle collider radius offset, same additive convention.</summary>
        public float[] cySpringExpressionAnkleCollisionRadius;

        /// <summary>Per-slot influence angle offset in degrees (Song <c>#1006</c>: <c>-4</c>).</summary>
        public float[] cySpringExpressionInfluenceAngle;

        /// <summary>Per-slot maximum influence angle offset in degrees.</summary>
        public float[] cySpringExpressionInfluenceMaxAngle;
    }

    [Serializable]
    public class LiveTimelineKeyCharaMotionNoiseDataList : LiveTimelineKeyDataListTemplate<LiveTimelineKeyCharaMotionNoise>
    {
    }
}
