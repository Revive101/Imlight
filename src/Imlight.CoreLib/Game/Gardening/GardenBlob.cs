/*
 * Imlight
 * Copyright (C) 2026 Revive101
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program. If not, see <http://www.gnu.org/licenses/>.
 *
 * ========================================================================
 * GARDEN BLOB
 * ========================================================================
 *
 * PURPOSE:
 * A house's garden as the client loads it: one "Garden" housing blob holding the GardeningProxy object (template 329071),
 * whose entry string is the house's plants in the client's compressed garden form. The client plants only in a zone that has it.
 *
 * USAGE EXAMPLE:
 * requests.Add(GardenBlob.RequestOf(house.Garden()));
 * SendToSocket(GardenBlob.MessageFor(house.LotGid, house.Garden()));
 *
 * NOTE:
 * - The client finds the GardeningBehavior on the blob's object and reads its entry string as the compressed garden,
 *   then makes that object the zone's garden. A serialized behavior instead is refused ("Decompress failed").
 * - The compressed form, little-endian: uint32 magic 0xDECADE02 (0xDECADE01 outside a blob), uint16 version (at most 4),
 *   uint16 plant count, then per plant: uint32 position XY (X high, Y low, 15 bits each, bit 15 the sign), float Z,
 *   uint32 template, uint32 (version 4; uint16 before) flags; a plant (not soil) then carries its pest, its shield, when
 *   its stage ends, when it began and the seconds to its next harvest.
 * - "Garden" is one of the client's housing blob subtypes.
 * - The garden is the house document's (HouseState.Garden); its revision moves with every change, and once more each time
 *   the house loads, as the other blobs' do, since its GID base is new then.
 * - A garden patch (MSG_PATCHGARDENING) must carry the blob's next revision and the proxy's GID id (the blob's base), or
 *   the client drops it; the client then compresses its garden back into its cached blob.
 * - Patch commands: 1 adds soil (flags 1), 2 removes the plant at a position (an exact match, a plant first, else soil),
 *   3 adds a plant (flags 0); a stage change is a remove and an add. 4 sets a plant's flags (TemplateID carries them;
 *   flag 2 is ready to harvest); 5 sets them after a harvest (Time the seconds to the next one) and takes an elder away;
 *   13 turns a mature plant into its next stage, ready to harvest. 6 takes a plant's pest away (TemplateID not 0; a
 *   wilting plant left well is young again); 7 puts a shield on (TemplateID the shield's object template; 0 summons a
 *   Pixie); 8 revives a dead plant to its young stage; 10 puts an elder in Second Spring (0x800: drawn mature; the
 *   harvest patch 5 would take an elder away, so its harvests go as its flags).
 * - No patch puts a given pest on a plant or takes a shield off: the garden is sent again whole. A garden spell's effect
 *   on a plant goes as its new flags (4): the client clears the needs' icons and revives a wilting plant with none left.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Housing.Houses;
using Imlight.CoreLib.Game.Housing.Items;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Gardening;

internal static class GardenBlob {

    internal const string SUB_TYPE = "Garden";

    private const byte PATCH_ADD_SEED = 1;
    private const byte PATCH_REMOVE = 2;
    private const byte PATCH_ADD_PLANT = 3;
    private const byte PATCH_SET_FLAGS = 4;
    private const byte PATCH_HARVEST = 5;
    private const byte PATCH_REMOVE_PEST = 6;
    private const byte PATCH_PEST_OR_SHIELD = 7;
    private const byte PATCH_REVIVE = 8;
    private const byte PATCH_SECOND_SPRING = 10;
    private const byte PATCH_BECOME_ELDER = 13;

    /// <summary>
    /// What changed a garden.
    /// </summary>
    internal enum GardenChangeKind {
        Growth,
        Harvest,
        Spell,
    }

    /// <summary>
    /// The patches a garden change sends, numbered in sending order: those sent at once, those sent once the plants removed
    /// have faded, and the flags of the plants added, once their models have loaded.
    /// </summary>
    internal sealed record GardenPatches(List<WIZARDHOUSING_50_PROTOCOL.MSG_PATCHGARDENING> Now,
                                         List<WIZARDHOUSING_50_PROTOCOL.MSG_PATCHGARDENING> AfterFade,
                                         List<WIZARDHOUSING_50_PROTOCOL.MSG_PATCHGARDENING> AfterLoad) {

        /// <summary>
        /// The garden is sent again whole instead (one revision): no patch puts a given pest on a plant, or takes a shield off.
        /// </summary>
        internal bool Resend { get; init; }

        internal int Count => Resend ? 1 : Now.Count + AfterFade.Count + AfterLoad.Count;

        internal static readonly GardenPatches None = new([], [], []);

    }

    private const uint PROXY_TEMPLATE_ID = 329071;
    private const uint COMPRESSION_MAGIC = 0xDECADE02;
    private const ushort COMPRESSION_VERSION = 4;
    private const float MAX_COORDINATE = 0x7FFF;
    private const uint NEGATIVE_COORDINATE_BIT = 0x8000;

    /// <summary>
    /// The entry announcing the garden blob, which the client asks for when its cached copy differs.
    /// </summary>
    internal static BlobRequestObject RequestOf(GardenSnapshot garden)
        => new() {
            m_subType = SUB_TYPE,
            m_versionNumber = garden.Revision,
            m_packageNumber = 0,
            m_userData = garden.GidBase,
            m_objectCount = 1,
        };

    /// <summary>
    /// The garden blob: the proxy object carrying the house's plants.
    /// </summary>
    internal static WIZARDHOUSING_50_PROTOCOL.MSG_SEND_BLOB MessageFor(ulong lotGid, GardenSnapshot garden) {
        var proxy = new PlacedItem { TemplateId = PROXY_TEMPLATE_ID, Custom = Compress(garden.Plots, DateTimeOffset.UtcNow.ToUnixTimeSeconds()) };

        return HousingBlobs.CreateBlobMessage(SUB_TYPE, garden.Revision, lotGid, garden.GidBase, [proxy.ToBlobObject()]);
    }

    /// <summary>
    /// Whether a position fits the compressed garden: whole units within 15 bits.
    /// </summary>
    internal static bool Fits(float x, float y, float z)
        => float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z)
           && MathF.Abs(MathF.Round(x)) <= MAX_COORDINATE && MathF.Abs(MathF.Round(y)) <= MAX_COORDINATE;

    /// <summary>
    /// Plans the patches that show garden changes, numbered from a revision.
    /// </summary>
    /// <param name="changes">Each plant before and after; after is null for a plant harvested away.</param>
    /// <param name="firstRevision">The revision of the first patch.</param>
    /// <param name="gidBase">The proxy's GID base.</param>
    /// <param name="now">The time, Unix seconds.</param>
    /// <param name="kind">What made the changes.</param>
    internal static GardenPatches Plan(IEnumerable<(GardenPlot Before, GardenPlot After)> changes, uint firstRevision, uint gidBase,
                                       long now, GardenChangeKind kind) {
        if (kind == GardenChangeKind.Growth && changes.Any(change => change.After is not null
                && (change.After.PestTemplate != change.Before.PestTemplate || change.After.ProtectionTemplate != change.Before.ProtectionTemplate))) {
            return new GardenPatches([], [], []) { Resend = true };
        }

        var nowPatches = new List<(byte Command, GardenPlot Plot)>();
        var afterFade = new List<(byte Command, GardenPlot Plot)>();
        var afterLoad = new List<(byte Command, GardenPlot Plot)>();
        foreach (var (before, after) in changes) {
            var stage = before is null ? null : GardenGrowth.SeedOf(before.TemplateId);
            if (before is null) {
                // New soil.
                nowPatches.Add((PATCH_ADD_SEED, after));
            } else if (kind == GardenChangeKind.Spell && SpellPatch(before, after) is { } spellPatch) {
                nowPatches.Add(spellPatch);
            } else if (kind == GardenChangeKind.Growth && after is not null && after.TemplateId == before.TemplateId
                       && after.Flags == before.Flags) {
                // Only the plant's own times moved (its next pest check, a need put off by its shield): the client has
                // nothing to show.
                continue;
            } else if (after is null) {
                // The client takes an elder away on its harvest patch, faded.
                nowPatches.Add((PATCH_HARVEST, before with { Flags = 0, HarvestAt = 0 }));
            } else if (kind == GardenChangeKind.Harvest && after.TemplateId == before.TemplateId
                       && stage?.m_plantStage != PlantStage.PS_Angel) {
                // A mature plant harvested: its flags, and the time to its next harvest (the client's hover).
                nowPatches.Add((PATCH_HARVEST, after));
            } else if (after.TemplateId == before.TemplateId
                       || (kind == GardenChangeKind.Spell && after.TemplateId == stage?.m_youngTemplateID && stage?.m_plantStage == PlantStage.PS_Wilting)) {
                // New flags; the client also revives a wilting plant whose needs are all met.
                nowPatches.Add((PATCH_SET_FLAGS, after));
            } else if (stage?.m_plantStage == PlantStage.PS_Mature && stage.m_nextStageTemplateID == after.TemplateId) {
                // The client's own change to elder: its next stage, ready, with the elder's effect.
                nowPatches.Add((PATCH_BECOME_ELDER, before));
            } else if (stage?.m_plantStage == PlantStage.PS_Dead && stage.m_youngTemplateID == after.TemplateId) {
                // The client's own revival: a dead plant back at its young stage.
                nowPatches.Add((PATCH_REVIVE, before));
            } else {
                nowPatches.Add((PATCH_REMOVE, before));
                afterFade.Add((PATCH_ADD_PLANT, after));
                if (GardenGrowth.SeedOf(after.TemplateId)?.m_plantStage == PlantStage.PS_Mature && (after.Flags & GardenGrowth.READY_FLAG) == 0) {
                    // A new mature plant: its flags and the time to its first harvest (the client's hover).
                    afterLoad.Add((PATCH_HARVEST, after));
                } else if (after.Flags != 0) {
                    afterLoad.Add((PATCH_SET_FLAGS, after));
                }
            }
        }

        var revision = firstRevision;
        var patches = new GardenPatches([], [], []);
        foreach (var (list, planned) in new[] { (patches.Now, nowPatches), (patches.AfterFade, afterFade), (patches.AfterLoad, afterLoad) }) {
            foreach (var (command, plot) in planned) {
                list.Add(Patch(command, plot, revision++, gidBase, now));
            }
        }

        return patches;
    }

    // The patches only a spell sends, in the order they are looked for; null for a spell change shown as any other.
    private static (byte Command, GardenPlot Plot)? SpellPatch(GardenPlot before, GardenPlot after) {
        if (after is null) {
            // Plowed up.
            return (PATCH_REMOVE, before);
        }

        if (before.PestTemplate != 0 && after.PestTemplate == 0) {
            // A pest zapped (the client also revives a wilting plant left well).
            return (PATCH_REMOVE_PEST, before with { TemplateId = before.PestTemplate });
        }

        if (after.ProtectionTemplate != before.ProtectionTemplate && after.ProtectionTemplate != 0) {
            // A shield (the client meets the needs it provides).
            return (PATCH_PEST_OR_SHIELD, before with { TemplateId = after.ProtectionTemplate });
        }

        return (after.Flags & GardenGrowth.SECOND_SPRING_FLAG) != 0 && (before.Flags & GardenGrowth.SECOND_SPRING_FLAG) == 0
            ? (PATCH_SECOND_SPRING, before with { TemplateId = 1 })
            : null;
    }

    /// <summary>
    /// The patch adding a plant: a just-planted seed, or a grown stage.
    /// </summary>
    internal static WIZARDHOUSING_50_PROTOCOL.MSG_PATCHGARDENING AddPatch(GardenPlot plot, uint revision, uint gidBase)
        => Patch((plot.Flags & GardenGrowth.SOIL_FLAG) != 0 ? PATCH_ADD_SEED : PATCH_ADD_PLANT, plot, revision, gidBase, 0);

    // The flag-setting patches (4 and 5) carry the new flags in TemplateID; the harvest patch (5) the seconds to the next
    // harvest in Time.
    private static WIZARDHOUSING_50_PROTOCOL.MSG_PATCHGARDENING Patch(byte command, GardenPlot plot, uint revision, uint gidBase, long now)
        => new() {
            Command = command,
            PositionX = plot.X,
            PositionY = plot.Y,
            PositionZ = plot.Z,
            PackageNumber = 0,
            VersionNumber = revision,
            GIDID = gidBase,
            TemplateID = command is PATCH_SET_FLAGS or PATCH_HARVEST ? plot.Flags : plot.TemplateId,
            Time = command == PATCH_HARVEST ? HarvestSeconds(plot, now) : (uint) plot.StageStart,
        };

    // The seconds to a plant's next harvest (the client's hover shows a mature plant's).
    private static uint HarvestSeconds(GardenPlot plot, long now)
        => plot.HarvestAt > now ? (uint) Math.Min(plot.HarvestAt - now, uint.MaxValue) : 0;

    // GardeningCompression in blob form (version 4): soil ends after its flags; a plant carries its pest, its shield, when
    // its stage ends, when it began and the seconds to its next harvest.
    private static byte[] Compress(IReadOnlyList<GardenPlot> plots, long now) {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(COMPRESSION_MAGIC);
        writer.Write(COMPRESSION_VERSION);
        writer.Write((ushort) Math.Min(plots.Count, ushort.MaxValue));
        for (var index = 0; index < plots.Count && index < ushort.MaxValue; index++) {
            var plot = plots[index];
            writer.Write((Pack(plot.X) << 16) | Pack(plot.Y));
            writer.Write(plot.Z);
            writer.Write(plot.TemplateId);
            writer.Write(plot.Flags);
            if ((plot.Flags & GardenGrowth.SOIL_FLAG) != 0) {
                continue;
            }

            writer.Write(plot.PestTemplate);
            writer.Write(plot.ProtectionTemplate);
            writer.Write((uint) GardenGrowth.StageEnd(plot));
            writer.Write((uint) plot.StageStart);
            writer.Write(HarvestSeconds(plot, now));
        }

        return stream.ToArray();
    }

    // A coordinate as the compressed garden holds it: whole units, bit 15 the sign.
    private static uint Pack(float value) {
        var magnitude = (uint) Math.Min(MathF.Abs(MathF.Round(value)), MAX_COORDINATE);

        return value < 0 && magnitude != 0 ? NEGATIVE_COORDINATE_BIT | magnitude : magnitude;
    }

}
