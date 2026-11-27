/*
 * Imlight
 * Copyright (C) 2025 Revive101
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
 * INTERACT TRAINER
 * ========================================================================
 *
 * PURPOSE:
 * Manages spell training interactions for NPCs, dynamically generating
 * spell training options based on player characteristics and spell requirements.
 *
 * USAGE EXAMPLE:
 *
 * NOTE:
 * Dynamically resolves spell training options from NPC spell inventory.
 * Considers player's magic school, level, and existing spellbook.
 *
 * TODO:
 *
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Game.Badges;
using Imlight.CoreLib.Game.WizBang;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;
using Imlight.CoreLib.WizardData.Models.World;

namespace Imlight.CoreLib.Game.Zone.Components;

internal sealed class InteractTrainerComponent(ZoneEntity entity) : ZoneEntityComponent(entity), IServiceComponent, IComponentFactory {

    // A trainer of spells trained for gold (cantrips, Monstrology's Extract spells) is
    // the client's "MonsterMagicTrainingService": its training window then prices in gold and, when the first spell's
    // school is "Cantrips", shows the cantrip doodles. A gardening vendor's garden spells (its template's
    // GardenTrainingBehavior, from SpiralDB) are its "GardenTrainingService".
    public string ServiceName     => _sellsGardenSpells ? "GardenTrainingService"
                                   : _sellsForGold ? "MonsterMagicTrainingService" : "WizTrainingService";
    public string NpcIcon         => null;
    public string NpcNameKey      => null;
    public string NpcTextKey      => "GUI_NPCInteractText";
    public WizBangs WizBang       => WizBangs.Training;
    public string StateName       => "Shop";
    public string InteractWizBang => "Registrar";
    public string DisplayKey      => "GUI_ShopOptionEquipment";

    public List<NPCSpellEntry> SpellInventory { get; private set; } = [];
    private bool _sellsForGold;
    private bool _sellsGardenSpells;
    private List<ServiceOptionBase> _serviceOptionBases = [];

    public static bool ShouldAttachToEntity(CoreTemplate template)
        // Attach if the template is an NPC and has a spell inventory in Dragon database.
        => template is GameObjectTemplate goTemplate
        && goTemplate.m_behaviors.Any(x => x is NPCBehaviorTemplate)
        && NpcSpellInventoryCollection.TryGetNpcInventory(goTemplate.m_templateID, out _);

    public override void OnStart() {
        // Search Dragon database for our spell inventory.
        if (    Entity.Template is not GameObjectTemplate goTemplate
            || !NpcSpellInventoryCollection.TryGetNpcInventory(goTemplate.m_templateID, out var spellInventory)) {
            Logger.Warning("Trainer {Trainer} has no spell inventory, so it teaches nothing.",
                Logger.Args(Entity.ActiveGameObject.m_debugName));

            return;
        }

        SpellInventory = spellInventory.Spells;
        _sellsForGold = SpellInventory.Count > 0
            && SpellInventory.All(spell => SpellTeacher.IsTrainedForGold(CoreObjectFactory.GetCoreTemplate(spell.TemplateID) as SpellTemplate));
        _sellsGardenSpells = SpellInventory.Count > 0
            && SpellInventory.All(spell => CoreObjectFactory.GetCoreTemplate(spell.TemplateID) is GardenSpellTemplate);
        InitializeServiceBases();
    }

    public IEnumerable<ServiceOptionBase> GetServiceOptions(Wizard wizard) {
        if (wizard is null) {
            return _serviceOptionBases;
        }

        // We've initialized a list of service option bases in InitializeServiceBases.
        // However, these options can change depending on how far the player has progressed.
        // We must now edit each service option to reflect the player's status.
        List<ServiceOptionBase> newServiceOptions = [];

        for (int i = 0; i < _serviceOptionBases.Count; i++) {
            var spellTemplate = (SpellTemplate) CoreObjectFactory.GetCoreTemplate(SpellInventory[i].TemplateID);

            var hasSpell = wizard.SpellbookBehavior.HasSpell((uint) SpellInventory[i].TemplateID);
            if (hasSpell) {
                continue;
            }

            var newBase = (WizTrainingOption) _serviceOptionBases[i];

            // If a wizard is the same school as the spell, it is free to train.
            var schoolName = wizard.MagicSchoolBehavior.MagicSchool.ToString();
            if (spellTemplate.m_sMagicSchoolName == schoolName) {
                newBase.m_trainingCost = 0;
            }
            else {
                newBase.m_trainingCost = SpellInventory[i].TrainingPoints;
            }

            // A spell trained for gold (a cantrip, an Extract spell, a garden spell) costs its template's m_baseCost, shown as the cost
            // in the gold training window, and needs the rank its entry's Level gives (the window's "Lvl" column).
            if (SpellTeacher.IsTrainedForGold(spellTemplate)) {
                newBase.m_trainingCost = spellTemplate.m_baseCost;
                // The client's gold training window keeps this flag (it checks the option's requirements only when
                // it is set), so it must already answer for the badges the purchase needs, or Train can be pressed
                // for a spell the server then refuses.
                newBase.m_bCanTrain = SpellTeacher.MeetsGoldTerms(wizard, SpellInventory[i], spellTemplate)
                    && !BadgeGate.Blocks(spellTemplate.m_purchaseRequirements, null, null, wizard, ZoneActor);
                newBase.m_failedRequirement = null;
                newServiceOptions.Add(newBase);
                continue;
            }

            // Check if wizard has enough training points to train the spell, and if the
            // wizard is high enough level to train the spell.
            if (wizard.MagicSchoolBehavior.TrainingPoints < newBase.m_trainingCost
                    || wizard.MagicSchoolBehavior.Level < SpellInventory[i].Level) {
                newBase.m_bCanTrain = false;
                newBase.m_failedRequirement = null;

                newServiceOptions.Add(newBase);
                continue;
            }

            // If the spell has no required spell, it can be trained, else check if the wizard has the required spell.
            if (SpellInventory[i].RequiredSpellID == 0) {
                newBase.m_bCanTrain = true;
                newBase.m_failedRequirement = null;
            }
            else {
                var hasReqSpell = wizard.SpellbookBehavior.HasSpell((uint) SpellInventory[i].RequiredSpellID);

                if (!hasReqSpell) {
                    var reqSpellTemplate = (SpellTemplate) CoreObjectFactory.GetCoreTemplate(SpellInventory[i].RequiredSpellID);

                    newBase.m_bCanTrain = false;
                    newBase.m_failedRequirement = new ReqHasSpell() {
                        m_applyNOT = false,
                        m_operator = Operator.ROP_AND,
                        m_spellName = reqSpellTemplate.m_name
                    };
                }
                else {
                    newBase.m_bCanTrain = true;
                    newBase.m_failedRequirement = null;
                }
            }

            newServiceOptions.Add(newBase);
        }

        return newServiceOptions;
    }

    public void OnServiceInteraction(IActorRef playerActor, Wizard playerCharacter, CoreObject playerObject, uint serviceOptionIndex) { }

    private void InitializeServiceBases() {
        // Foreach spell in the inventory, create a service option. This method serves to initialize defaults.
        // When a player interacts with this object, we'll go back and edit each service option
        // depending on the player's current level, school, and existing spell inventory.
        _serviceOptionBases = [];

        foreach (var spell in SpellInventory) {
            var template = CoreObjectFactory.GetCoreTemplate(spell.TemplateID);
            if (template is null || template is not SpellTemplate spellTemplate) {
                Logger.Warning("Trainer {TemplateId} teaches spell template {SpellTemplateId}, which is not a spell in " +
                               "the game files; it is left out.",
                    Logger.Args(Entity.ActiveGameObject.m_templateID.Full, spell.TemplateID));

                continue;
            }

            var spellOption = new WizTrainingOption {
                m_iconKey = WizBang.ToString(),
                m_serviceName = ServiceName,

                m_spellName = spellTemplate.m_name,
                m_displayKey = spellTemplate.m_displayName,
                m_requiredLevel = spell.Level,
                m_trainingIndex = SpellInventory.IndexOf(spell),
                m_trainingCost = spellTemplate.m_trainingCost,
            };

            if (spell.RequiredSpellID != 0) {
                var reqTemplate = CoreObjectFactory.GetCoreTemplate(spell.RequiredSpellID);
                if (reqTemplate is null || reqTemplate is not SpellTemplate reqSpellTemplate) {
                    Logger.Warning("Trainer {TemplateId} requires spell template {SpellTemplateId}, which is not a spell " +
                                   "in the game files; the spell that needs it is left out.",
                        Logger.Args(Entity.ActiveGameObject.m_templateID.Full, spell.RequiredSpellID));

                    continue;
                }

                spellOption.m_requirements = new RequirementList() {
                    m_applyNOT = false,
                    m_operator = Operator.ROP_AND,
                    m_requirements = new List<Requirement>() {
                        new ReqHasSpell() {
                            m_applyNOT = false,
                            m_operator = Operator.ROP_AND,
                            m_spellName = reqSpellTemplate.m_name,
                        }
                    }
                };
            }
            else {
                // A cantrip's own purchase requirements (its rank's badge, and a story badge from rank 2 on): the client
                // checks an option's requirements before it lets Train be pressed.
                spellOption.m_requirements = (spellTemplate as CantripsSpellTemplate)?.m_purchaseRequirements;
            }

            _serviceOptionBases.Add(spellOption);
        }
    }

}
