using System.Linq;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using Config;
using NUnit.Framework;

public class ConfigParserTests
{
    internal const string ValidXml = @"<GameConfig>
  <Release><Version>0.18.0</Version><Name>Briefing</Name></Release>
  <Resources><PassiveGenerationRate>5</PassiveGenerationRate><StartingResources>1000</StartingResources><MiningRate>10</MiningRate><RichGemMultiplier>2.5</RichGemMultiplier><DecayPercentPerSecond>5</DecayPercentPerSecond></Resources>
  <Match><Scene>Map_2</Scene><CountdownSeconds>5</CountdownSeconds><ReconnectSeconds>60</ReconnectSeconds><Map><Size>1024</Size><Seed>0</Seed><GemChance>0.04</GemChance><LayoutSizes>128 256</LayoutSizes><StartSites>8 16</StartSites><Expansions>2 4</Expansions><CentralAreas>1 1</CentralAreas><RegionScale>100 100</RegionScale><LaneScale>100 100</LaneScale><CaveDepth>3 5</CaveDepth><OutcropShare>0.08</OutcropShare><ChokepointShare>0.4</ChokepointShare><LaneWidth>6 10</LaneWidth><ChokeWidth>3 6</ChokeWidth><MinStartDistance>0.1</MinStartDistance><MaxStartDistance>0.6</MaxStartDistance><ExpansionGemTiles>30</ExpansionGemTiles><CentralRichGemTiles>8 16</CentralRichGemTiles><RichMinStartDistance>0.15</RichMinStartDistance><RichStartClearance>48</RichStartClearance><EdgeTiles>4</EdgeTiles></Map></Match>
  <Simulation><TickRate>20</TickRate><TargetSearchSliceTicks>8</TargetSearchSliceTicks><SeparationIntervalTicks>2</SeparationIntervalTicks><SeparationStrength>1</SeparationStrength><HashCellSize>5</HashCellSize><MaxFieldRebuildsPerTick>2</MaxFieldRebuildsPerTick><MaxUnits>100000</MaxUnits><MaxEntities>131072</MaxEntities><FogCellSize>2</FogCellSize><VisionIntervalTicks>4</VisionIntervalTicks></Simulation>
  <Replication><CorrectionIntervalTicks>4</CorrectionIntervalTicks><CorrectionThreshold>0.25</CorrectionThreshold><DeltaScale>8</DeltaScale><OffscreenThreshold>2</OffscreenThreshold><OffscreenIntervalTicks>20</OffscreenIntervalTicks><SnapshotBytesPerSecond>262144</SnapshotBytesPerSecond><RouteTolerance>1</RouteTolerance></Replication>
  <Orders><MaxQueued>4</MaxQueued><MaxDigArea>24</MaxDigArea></Orders>
  <TargetLines><HoldSeconds>1.5</HoldSeconds><Max>200</Max></TargetLines>
  <AttackOrder><RepathTiles>2</RepathTiles><RepathSeconds>0.5</RepathSeconds></AttackOrder>
  <RangeRings><Max>64</Max><MergeOverlap>0.8</MergeOverlap></RangeRings>
  <Summary><SampleSeconds>10</SampleSeconds><MaxPoints>360</MaxPoints><FightCellTiles>32</FightCellTiles><FightWindowSeconds>20</FightWindowSeconds><FightMinWorth>600</FightMinWorth><MaxFights>30</MaxFights></Summary>
  <Bomber><LastGaspHealth>0.1</LastGaspHealth><ChainPasses>4</ChainPasses><FriendlyDamage>0.1</FriendlyDamage><LeapReach>6</LeapReach><LeapSeconds>0.6</LeapSeconds><ArmyTiles>5</ArmyTiles><ContactTiles>0.8</ContactTiles></Bomber>
  <Combat><MinHit>1</MinHit></Combat>
  <Burn><Dps>6</Dps><Seconds>4</Seconds><LightUnit>1</LightUnit><HeavyUnit>0.5</HeavyUnit><Building>1</Building></Burn>
  <Artillery><ShellSpeed>14</ShellSpeed><LeadAim>1</LeadAim><LeadCapTiles>4</LeadCapTiles><FriendlyDamage>0.25</FriendlyDamage><IncomingSeconds>0.6</IncomingSeconds></Artillery>
  <Sniper><AimSeconds>2</AimSeconds><StillSpeed>0.5</StillSpeed></Sniper>
  <Effects><MaxFires>512</MaxFires></Effects>
  <MinimapCombat><CellTiles>16</CellTiles><PulseSeconds>1.5</PulseSeconds><QuietSeconds>3</QuietSeconds><Max>32</Max></MinimapCombat>
  <PlacementMinimap><MarkerPixels>8</MarkerPixels></PlacementMinimap>
  <Formation><Spacing>1.2</Spacing><LooseTiles>4</LooseTiles><SlotTiles>12</SlotTiles><LostTiles>20</LostTiles></Formation>
  <AutoWork><Radius>8</Radius><RepairBelow>0.9</RepairBelow><SliceTicks>10</SliceTicks></AutoWork>
  <Pings><CooldownSeconds>0.5</CooldownSeconds><ShowSeconds>4</ShowSeconds></Pings>
  <Defend><RespondTiles>12</RespondTiles><StepTiles>8</StepTiles><AlarmCellTiles>16</AlarmCellTiles><IntervalTicks>10</IntervalTicks></Defend>
  <Diplomacy><ChangeCooldownSeconds>2</ChangeCooldownSeconds></Diplomacy>
  <Lobby><MapSizes>256 512 1024</MapSizes><StartingResources>500 1000 2500 5000</StartingResources><StartOptions>1 3 4</StartOptions><StartPickSeconds>0 15 45</StartPickSeconds><StartPickDefault>45</StartPickDefault><SpareStartSites>2</SpareStartSites><Visibility>Friends</Visibility></Lobby>
  <MenuBattle><UnitsPerArmy>1500</UnitsPerArmy><MapSize>512</MapSize><Seed>7</Seed></MenuBattle>
  <Gifting><CooldownSeconds>5</CooldownSeconds></Gifting>
  <Alerts><ThrottleSeconds>10</ThrottleSeconds><AreaTiles>32</AreaTiles><ShowSeconds>8</ShowSeconds></Alerts>
  <Siege><MineTriggerRadius>1.5</MineTriggerRadius><MineFriendlyDamage>0.1</MineFriendlyDamage><BuildPower>25</BuildPower><DemolishRefund>0.5</DemolishRefund><RepairCostPerHealth>0.2</RepairCostPerHealth><WorkReach>1.6</WorkReach><DigTime>1.5</DigTime><GemPayout>150</GemPayout><RichGemPayout>375</RichGemPayout><WallCost>5</WallCost><WallHealth>150</WallHealth><MaxWallLine>64</MaxWallLine><BlastRadius>2.5</BlastRadius><BlastDamage>200</BlastDamage><RadarClearSeconds>5</RadarClearSeconds><RadarAlertCooldownSeconds>30</RadarAlertCooldownSeconds><JamRadius>12</JamRadius><JamSight>3</JamSight></Siege>
  <Audio><BattleDeathsPerSecond>3</BattleDeathsPerSecond><BattleHoldSeconds>20</BattleHoldSeconds></Audio>
  <Replays><Enabled>1</Enabled><MaxMegabytes>512</MaxMegabytes><KeepCount>50</KeepCount><FogSeconds>1</FogSeconds><MarkerLeadSeconds>5</MarkerLeadSeconds></Replays>
  <Ai><Callsigns>Cmdr. A, Maj. B, Capt. C, Col. D, Lt. E, Maj. F, Capt. G, Cmdr. H, Col. I</Callsigns>
    <Difficulty name=""Easy""><Speed>0</Speed><Mistakes>0.25</Mistakes></Difficulty>
    <Difficulty name=""Normal""><Speed>0.5</Speed><Mistakes>0.1</Mistakes></Difficulty>
    <Difficulty name=""Hard""><Speed>1</Speed><Mistakes>0</Mistakes></Difficulty>
    <Style name=""Rusher""><FirstProducer>Barracks</FirstProducer><ArmyMix>Scout:2 Tank:6</ArmyMix><Producers>Barracks:2 HeavyFactory:1</Producers><Miners>4</Miners><MinersPerExpansion>3</MinersPerExpansion><FirstAttackSeconds>200</FirstAttackSeconds><AttackArmySize>10</AttackArmySize><AttackRatioScale>1</AttackRatioScale><AttackIntervalSeconds>90</AttackIntervalSeconds><Turrets>2</Turrets><Walls>0</Walls><HoldsChokes>0</HoldsChokes><IdlePatienceSeconds>120</IdlePatienceSeconds><IdleFloor>0.75</IdleFloor><WallLanes>1</WallLanes></Style>
    <Style name=""Turtle""><FirstProducer>Barracks</FirstProducer><ArmyMix>Tank:2 Heavy:4 Artillery:4</ArmyMix><Producers>Barracks:1 HeavyFactory:2</Producers><Miners>4</Miners><MinersPerExpansion>3</MinersPerExpansion><FirstAttackSeconds>200</FirstAttackSeconds><AttackArmySize>10</AttackArmySize><AttackRatioScale>1</AttackRatioScale><AttackIntervalSeconds>90</AttackIntervalSeconds><Turrets>2</Turrets><Walls>0</Walls><HoldsChokes>0</HoldsChokes><IdlePatienceSeconds>120</IdlePatienceSeconds><IdleFloor>0.75</IdleFloor><WallLanes>1</WallLanes></Style>
    <Style name=""Expander""><FirstProducer>Barracks</FirstProducer><ArmyMix>Tank:5 Heavy:2</ArmyMix><Producers>Barracks:2</Producers><Miners>4</Miners><MinersPerExpansion>3</MinersPerExpansion><FirstAttackSeconds>200</FirstAttackSeconds><AttackArmySize>10</AttackArmySize><AttackRatioScale>1</AttackRatioScale><AttackIntervalSeconds>90</AttackIntervalSeconds><Turrets>2</Turrets><Walls>0</Walls><HoldsChokes>0</HoldsChokes><IdlePatienceSeconds>120</IdlePatienceSeconds><IdleFloor>0.75</IdleFloor><WallLanes>1</WallLanes></Style>
    <Style name=""Balanced""><FirstProducer>Barracks</FirstProducer><ArmyMix>Tank:4 Heavy:2 Digger:1 Bomber:1</ArmyMix><Producers>Barracks:2 HeavyFactory:1 SiegeWorkshop:1</Producers><Miners>4</Miners><MinersPerExpansion>3</MinersPerExpansion><FirstAttackSeconds>200</FirstAttackSeconds><AttackArmySize>10</AttackArmySize><AttackRatioScale>1</AttackRatioScale><AttackIntervalSeconds>90</AttackIntervalSeconds><Turrets>2</Turrets><Walls>0</Walls><HoldsChokes>0</HoldsChokes><IdlePatienceSeconds>120</IdlePatienceSeconds><IdleFloor>0.75</IdleFloor><WallLanes>1</WallLanes></Style>
    <Diplomacy><PeaceSeconds>60</PeaceSeconds><GrudgeSeconds>180</GrudgeSeconds><WinningRatio>1.5</WinningRatio><LosingRatio>0.8</LosingRatio><GiftSurplus>3000</GiftSurplus><GiftSurplusSeconds>60</GiftSurplusSeconds><GiftShare>0.25</GiftShare><GiftPeaceFactor>0.5</GiftPeaceFactor></Diplomacy>
    <Concede><MinMinutes>10</MinMinutes><Seconds>60</Seconds><Ratio>0.1</Ratio><SeenWindowSeconds>120</SeenWindowSeconds><IncomeSeconds>60</IncomeSeconds></Concede><Brain><BudgetBurstSeconds>5</BudgetBurstSeconds><ProposalWaitSeconds>10</ProposalWaitSeconds><ThreatRadius>14</ThreatRadius><ArmyMemorySeconds>180</ArmyMemorySeconds><EventMemorySeconds>30</EventMemorySeconds><Speed><ThinkSeconds><At0>1.0</At0><At1>0.25</At1><Min>0.05</Min><Max>10</Max></ThinkSeconds><ActionsPerMinute><At0>30</At0><At1>300</At1><Min>1</Min><Max>3000</Max></ActionsPerMinute><ReactionSeconds><At0>6</At0><At1>0.5</At1><Min>0</Min><Max>60</Max></ReactionSeconds><PlanSteps><At0>8</At0><At1>64</At1><Min>1</Min><Max>256</Max></PlanSteps></Speed></Brain><Reach><TilesPerThink>262144</TilesPerThink><BreachSeconds>90</BreachSeconds><BreachStage>6</BreachStage></Reach><Warpath><AxisHalfLifeSeconds>180</AxisHalfLifeSeconds><PostRadius>12</PostRadius><PostSeconds>30</PostSeconds><MaxForwardBases>2</MaxForwardBases><SafetyWeight>1</SafetyWeight><WallCheckSeconds>15</WallCheckSeconds><WallGraceSeconds>120</WallGraceSeconds><WallBuilderWaitSeconds>60</WallBuilderWaitSeconds></Warpath><Planner><LogSize>512</LogSize><UnreachableTries>2</UnreachableTries><OpenSeconds>180</OpenSeconds></Planner><Commander><GoalSeconds>3</GoalSeconds><SwitchMargin>0.25</SwitchMargin><DeadlineSlack>1.5</DeadlineSlack><CommitSeconds>60</CommitSeconds><GoalHorizonSeconds>240</GoalHorizonSeconds><ForecastSeconds>90</ForecastSeconds><MaxBuilders>24</MaxBuilders><ExpansionBuilders>2</ExpansionBuilders><BuilderHorizonSeconds>90</BuilderHorizonSeconds><BuilderWorkShare>0.6</BuilderWorkShare><RepairShare>1</RepairShare><WallReach>18</WallReach><MaxWallSpan>16</MaxWallSpan><PincerSlack>10</PincerSlack><PullBackHealth>0.35</PullBackHealth><KiteMargin>1.5</KiteMargin><KiteSeconds>1.5</KiteSeconds><ForecastConfidence>0.4</ForecastConfidence><FailedRaise>1.3</FailedRaise><GiveUpAttempts>3</GiveUpAttempts><JoinStrength>0.5</JoinStrength><JoinSeconds>10</JoinSeconds><ForecastTrust>0.3</ForecastTrust><MaxObjectives>8</MaxObjectives><AmbitionSeconds>3</AmbitionSeconds><BucketSeconds>10</BucketSeconds><RestSeconds>60</RestSeconds><CommitMaxSeconds>600</CommitMaxSeconds><PlaceRefusals>3</PlaceRefusals><ProducerWaitSeconds>30</ProducerWaitSeconds><OpeningScoutSeconds>120</OpeningScoutSeconds><ClaimMargin>10</ClaimMargin><ClaimLosses>2</ClaimLosses><CapabilityFirstUnits>2</CapabilityFirstUnits><ProbeStrength>120</ProbeStrength><DefendClearSeconds>15</DefendClearSeconds><Ambitions><OpeningSeconds>30</OpeningSeconds><Eliminate><Base>1</Base><DefenceWeight>1</DefenceWeight><AllyPushBonus>0.5</AllyPushBonus><ArmyLeadSeconds>150</ArmyLeadSeconds><KnowFreshSeconds>120</KnowFreshSeconds><ArmyWorth>1</ArmyWorth><KnowWorth>0.6</KnowWorth><StrikeWorth>0.5</StrikeWorth><BreachWorth>0.8</BreachWorth></Eliminate><Survive><Base>0.3</Base><ThreatWeight>1</ThreatWeight><ForecastWeight>1</ForecastWeight><LossWeight>1</LossWeight><ThreatMin>90</ThreatMin><HoldThreat>0.25</HoldThreat><DefendMargin>1.2</DefendMargin><DefendValue>100</DefendValue><RecoverSeconds>90</RecoverSeconds></Survive><Prosper><Base>1</Base><IncomeWantAt0>20</IncomeWantAt0><IncomeWantPerMinute>60</IncomeWantPerMinute><BankWeight>0.5</BankWeight><BankRef>5000</BankRef><ExpandCandidates>3</ExpandCandidates></Prosper><Support><AllyAttacked>1.5</AllyAttacked><AllyPush>0.8</AllyPush></Support></Ambitions><Develop><Candidates>2</Candidates><DefencesWorth>1</DefencesWorth><ProducersWorth>0.8</ProducersWorth><IntelWorth>0.5</IntelWorth><RestoreWorth>1</RestoreWorth><LevelRef>6</LevelRef><MineLevel>0.25</MineLevel><DefencePressure>1</DefencePressure><MaxTurrets>6</MaxTurrets><TurretsPerPlan>2</TurretsPerPlan><ForwardRatio>0.75</ForwardRatio><MaxProducers>3</MaxProducers><MinesPerLane>3</MinesPerLane><MineAhead>4</MineAhead><MineSpacing>2</MineSpacing><JammerReach>60</JammerReach></Develop><Backline><Units>Artillery:0.8 Sniper:0.8</Units><TrailTiles>6</TrailTiles><Seconds>2</Seconds><Slack>3</Slack></Backline><Methods><Method name=""TakeRegion.Full"">1</Method><Method name=""TakeRegion.Quick"">1</Method><Method name=""TakeRegion.Forward"">1</Method><Method name=""HoldLane.Turrets"">1</Method><Method name=""HoldLane.Wall"">1</Method><Method name=""HoldLane.Guard"">1</Method><Method name=""Army.Produce"">1</Method><Method name=""Army.ExpandProduction"">1</Method><Method name=""Capability.Tech"">1</Method><Method name=""Know.Scout"">1</Method><Method name=""Know.Radar"">1</Method><Method name=""Know.Probe"">1</Method><Method name=""Strike.Raid"">1</Method><Method name=""Strike.Post"">1</Method><Method name=""DestroyBase.Timing"">1</Method><Method name=""DestroyBase.Siege"">1</Method><Method name=""DestroyBase.Starve"">1</Method><Method name=""DestroyBase.Joint"">1</Method><Method name=""Defend.Hold"">1</Method><Method name=""Defend.Respond"">1</Method><Method name=""Defend.Recall"">1</Method><Method name=""Develop.Turrets"">1</Method><Method name=""Develop.Wall"">1</Method><Method name=""Develop.Mines"">1</Method><Method name=""Develop.Producer"">1</Method><Method name=""Develop.Jammer"">1</Method><Method name=""Develop.Radar"">1</Method><Method name=""Develop.Rebuild"">1</Method></Methods></Commander><Layout><CorridorWidth>3</CorridorWidth><DefenceReach>10</DefenceReach><PlotFailLimit>2</PlotFailLimit><LayoutSeconds>120</LayoutSeconds><LayoutTilesPerThink>4096</LayoutTilesPerThink></Layout><Defence><AlarmRadius>12</AlarmRadius><AlarmQuietSeconds>10</AlarmQuietSeconds><ResponseAdvantage>1.3</ResponseAdvantage><MainResponseShare>0.5</MainResponseShare></Defence><Play><OptionRadius>18</OptionRadius><OptionGemWeight>1</OptionGemWeight><OptionOpenWeight>0.05</OptionOpenWeight><OptionExpansionWeight>40</OptionExpansionWeight><OptionExpansionReach>140</OptionExpansionReach><OptionTeammateWeight>0.3</OptionTeammateWeight><ExpansionDistanceScale>120</ExpansionDistanceScale><BaseRadius>24</BaseRadius><BuildingGap>1</BuildingGap><PlacementTriesPerThink>600</PlacementTriesPerThink><PendingSeconds>5</PendingSeconds><BlockedSeconds>60</BlockedSeconds><SearchRetrySeconds>15</SearchRetrySeconds><ReplanSeconds>30</ReplanSeconds><DefenceSpread>6</DefenceSpread><BuildersPerBlueprint>2</BuildersPerBlueprint><AssignSeconds>4</AssignSeconds><RepairBelow>0.6</RepairBelow><QueueAhead>2</QueueAhead><QueueBatch>10</QueueBatch><UpkeepIncomeShare>0.8</UpkeepIncomeShare><UpkeepFloorSeconds>3</UpkeepFloorSeconds><UpkeepBankSeconds>120</UpkeepBankSeconds><UpkeepHeadroom>25</UpkeepHeadroom><GatherDistance>12</GatherDistance><ArmyRadius>14</ArmyRadius><OrderSeconds>3</OrderSeconds><ReinforceSize>4</ReinforceSize><DefendRadius>40</DefendRadius><CounterShift>0.5</CounterShift><BuildingCounterWeight>0.5</BuildingCounterWeight><SpotterLead>4</SpotterLead><BomberClump>3</BomberClump><BomberChecks>16</BomberChecks><ScoutAfterSeconds>20</ScoutAfterSeconds><DefenceDistance>3</DefenceDistance><MaxDefendedSpots>2</MaxDefendedSpots><WallGap>2</WallGap><RetreatSeconds>15</RetreatSeconds><TurretStrength>2</TurretStrength><StageDistance>18</StageDistance><StageShare>0.7</StageShare><StageSeconds>45</StageSeconds><MaxedAttackResources>1500</MaxedAttackResources><StuckBlueprintSeconds>60</StuckBlueprintSeconds><MarchSeconds>240</MarchSeconds><ScoutsFullMapSize>1024</ScoutsFullMapSize><ScoutStopSeconds>90</ScoutStopSeconds><MarchSlack>1.5</MarchSlack><RegroupShare>0.5</RegroupShare><SaturatedSeconds>45</SaturatedSeconds><StuckPatch>4</StuckPatch><StageMinShare>0.5</StageMinShare><StragglerRadius>3</StragglerRadius><RetreatLossShare>0.35</RetreatLossShare></Play><Policy><Builders>7</Builders><Peace>WhenLosingOrThirdParty</Peace><GiftsSurplus>1</GiftsSurplus><ExtraProducers>3</ExtraProducers><IncomePerProducer>90</IncomePerProducer><UpkeepReserveSeconds>15</UpkeepReserveSeconds><BuildingUpkeepShare>0.6</BuildingUpkeepShare><BankHigh>1500</BankHigh><BankSeconds>30</BankSeconds><EarlyTurrets>3</EarlyTurrets><DefendsChokepoints>1</DefendsChokepoints><Scouts>3</Scouts><AttackAdvantage>1.3</AttackAdvantage><RetreatAdvantage>0.4</RetreatAdvantage><Mistakes><Misjudge><Rate>1.15</Rate><MaxSpread>0.4</MaxSpread></Misjudge><Misread><Rate>1.15</Rate><MaxSpread>0.5</MaxSpread></Misread><Stale><Rate>1.15</Rate><Seconds>60</Seconds></Stale><Forget><Rate>0.6</Rate></Forget><Choice><Rate>1.15</Rate></Choice><Timing><Rate>1.15</Rate></Timing><Commit><Rate>1.15</Rate><Seconds>15</Seconds></Commit><Upkeep><Rate>1.15</Rate></Upkeep><Skip><Rate>0.6</Rate></Skip><Late><Rate>1.15</Rate><Seconds>3</Seconds></Late><Idle><Rate>1.15</Rate><Seconds>5</Seconds></Idle></Mistakes><SplashTargets>1.5</SplashTargets><ShellHitShare>0.7</ShellHitShare><RangeWeight>0.3</RangeWeight><BomberFightSeconds>10</BomberFightSeconds><Retreats>1</Retreats><FocusFire>1</FocusFire><KeepsBacklineBack>1</KeepsBacklineBack><Spotters>1</Spotters><DigsPastWalls>1</DigsPastWalls><HqValue>1500</HqValue><MinerIncomeValue>150</MinerIncomeValue><AvoidSeconds>240</AvoidSeconds><HomeGuardShare>0.2</HomeGuardShare><HomeGuardSeconds>300</HomeGuardSeconds><RaidSize>4</RaidSize><RaidMinSpeed>6</RaidMinSpeed><BadTrade>0.6</BadTrade><GoodTrade>1.5</GoodTrade><CautionUp>1.25</CautionUp><CautionDown>0.9</CautionDown><MinCaution>0.8</MinCaution><MaxCaution>2</MaxCaution><TurretCounterBoost>2</TurretCounterBoost><ModelHalfLife>120</ModelHalfLife><RushUnits>4</RushUnits><RushSeconds>240</RushSeconds><FastExpandSeconds>360</FastExpandSeconds><SlipSeconds>10</SlipSeconds><EconomyShare>0.4</EconomyShare><Variation>0.2</Variation><GatherAngle>30</GatherAngle></Policy><Counters><Counter seen=""Heavy"">Sniper:2 Artillery:2</Counter><Counter building=""HeavyFactory"">Sniper:2</Counter></Counters></Ai>
  <DamageTable><Entry attacker=""Tank"" target=""Unit"">1.0</Entry><Entry attacker=""Tank"" target=""Building"">1.0</Entry><Entry attacker=""Tank"" target=""Wall"">0.5</Entry><Entry attacker=""Digger"" target=""Unit"">0.5</Entry><Entry attacker=""Digger"" target=""Wall"">6</Entry><Entry attacker=""GunTurret"" target=""Unit"">1.5</Entry><Entry attacker=""GunTurret"" target=""HeavyUnit"">0.4</Entry><Entry attacker=""GunTurret"" target=""Building"">0.5</Entry><Entry attacker=""GunTurret"" target=""Wall"">0.5</Entry></DamageTable>
  <Units>
    <Unit type=""Tank""><Health>100</Health><Damage>10</Damage><Range>5</Range><AttackInterval>1</AttackInterval><MoveSpeed>5</MoveSpeed><UpfrontCost>50</UpfrontCost><RunningCost>2</RunningCost><Radius>0.35</Radius><SizeClass>0</SizeClass><Sight>8</Sight><Armour>Light</Armour><BuildSeconds>1</BuildSeconds></Unit>
    <Unit type=""Builder""><Health>60</Health><Damage>0</Damage><Range>1</Range><AttackInterval>1</AttackInterval><MoveSpeed>5</MoveSpeed><UpfrontCost>60</UpfrontCost><RunningCost>2</RunningCost><Radius>0.35</Radius><SizeClass>0</SizeClass><Sight>6</Sight><Armour>Light</Armour><BuildSeconds>2</BuildSeconds></Unit>
    <Unit type=""Digger""><Health>120</Health><Damage>4</Damage><Range>1.5</Range><AttackInterval>1</AttackInterval><MoveSpeed>4</MoveSpeed><UpfrontCost>120</UpfrontCost><RunningCost>4</RunningCost><Radius>0.4</Radius><SizeClass>0</SizeClass><Sight>6</Sight><Armour>Light</Armour><BuildSeconds>1</BuildSeconds></Unit>
    <Unit type=""Scout""><Health>40</Health><Damage>4</Damage><Range>4</Range><AttackInterval>0.5</AttackInterval><MoveSpeed>9</MoveSpeed><UpfrontCost>30</UpfrontCost><RunningCost>1</RunningCost><Radius>0.3</Radius><SizeClass>0</SizeClass><Sight>12</Sight><Armour>Light</Armour><BuildSeconds>0.7</BuildSeconds></Unit>
    <Unit type=""Heavy""><Health>400</Health><Damage>30</Damage><Range>5</Range><AttackInterval>1.5</AttackInterval><MoveSpeed>2.5</MoveSpeed><UpfrontCost>200</UpfrontCost><RunningCost>6</RunningCost><Radius>0.7</Radius><SizeClass>1</SizeClass><Sight>7</Sight><Armour>Heavy</Armour><BuildSeconds>5</BuildSeconds></Unit>
    <Unit type=""Artillery""><Health>120</Health><Damage>40</Damage><Range>14</Range><AttackInterval>4</AttackInterval><MoveSpeed>2.5</MoveSpeed><UpfrontCost>220</UpfrontCost><RunningCost>6</RunningCost><Radius>0.7</Radius><SizeClass>1</SizeClass><Sight>7</Sight><Armour>Heavy</Armour><BuildSeconds>6</BuildSeconds><Splash>2</Splash><MinRange>4</MinRange></Unit>
    <Unit type=""Sniper""><Health>50</Health><Damage>60</Damage><Range>16</Range><AttackInterval>3</AttackInterval><MoveSpeed>4</MoveSpeed><UpfrontCost>150</UpfrontCost><RunningCost>4</RunningCost><Radius>0.35</Radius><SizeClass>0</SizeClass><Sight>10</Sight><Armour>Light</Armour><BuildSeconds>4</BuildSeconds><MinRange>3</MinRange></Unit>
    <Unit type=""Flamethrower""><Health>90</Health><Damage>6</Damage><Range>2.5</Range><AttackInterval>0.5</AttackInterval><MoveSpeed>4.5</MoveSpeed><UpfrontCost>70</UpfrontCost><RunningCost>2</RunningCost><Radius>0.35</Radius><SizeClass>0</SizeClass><Sight>6</Sight><Armour>Light</Armour><BuildSeconds>1.5</BuildSeconds><Splash>1.5</Splash></Unit>
    <Unit type=""Bomber""><Health>30</Health><Damage>0</Damage><Range>0.8</Range><AttackInterval>1</AttackInterval><MoveSpeed>8</MoveSpeed><UpfrontCost>60</UpfrontCost><RunningCost>1</RunningCost><Radius>0.3</Radius><SizeClass>0</SizeClass><Sight>6</Sight><Armour>Light</Armour><BuildSeconds>1</BuildSeconds><BlastRadius>2</BlastRadius><BlastDamage>150</BlastDamage></Unit>
  </Units>
  <Buildings>
    <Building type=""Base""><Health>500</Health><Width>3</Width><Height>3</Height><UpfrontCost>0</UpfrontCost><RunningCost>0</RunningCost><Sight>4</Sight></Building>
    <Building type=""Miner""><Health>50</Health><Width>1</Width><Height>1</Height><UpfrontCost>50</UpfrontCost><RunningCost>0</RunningCost><Sight>4</Sight></Building>
    <Building type=""Barracks""><Health>300</Health><Width>2</Width><Height>2</Height><UpfrontCost>200</UpfrontCost><RunningCost>20</RunningCost><Sight>4</Sight></Building>
    <Building type=""Mine""><Health>40</Health><Width>1</Width><Height>1</Height><UpfrontCost>75</UpfrontCost><RunningCost>1</RunningCost><Sight>0</Sight></Building>
    <Building type=""Radar""><Health>200</Health><Width>2</Width><Height>2</Height><UpfrontCost>250</UpfrontCost><RunningCost>5</RunningCost><Sight>20</Sight></Building>
    <Building type=""HeavyFactory""><Health>500</Health><Width>3</Width><Height>3</Height><UpfrontCost>400</UpfrontCost><RunningCost>30</RunningCost><Sight>6</Sight></Building>
    <Building type=""SiegeWorkshop""><Health>300</Health><Width>2</Width><Height>2</Height><UpfrontCost>250</UpfrontCost><RunningCost>20</RunningCost><Sight>6</Sight></Building>
    <Building type=""GunTurret""><Health>350</Health><Width>1</Width><Height>1</Height><UpfrontCost>150</UpfrontCost><RunningCost>4</RunningCost><Sight>8</Sight><Damage>8</Damage><Range>7</Range><AttackInterval>0.4</AttackInterval></Building>
    <Building type=""Jammer""><Health>200</Health><Width>2</Width><Height>2</Height><UpfrontCost>200</UpfrontCost><RunningCost>6</RunningCost><Sight>6</Sight></Building>
  </Buildings>
</GameConfig>";

    [Test]
    public void MoreUnitsThanIdsIsRefused()
    {
        var errors = new List<string>();
        ConfigParser.Parse(ValidXml.Replace("<MaxUnits>100000</MaxUnits>", "<MaxUnits>200000</MaxUnits>"), errors);
        Assert.IsTrue(errors.Exists(e => e.Contains("MaxUnits") && e.Contains("MaxEntities")), string.Join("; ", errors));
    }

    [Test]
    public void TheOldPerPlayerCapKeyIsNamedInTheError()
    {
        var errors = new List<string>();
        ConfigParser.Parse(ValidXml.Replace("<MaxUnits>100000</MaxUnits>", "<MaxUnits>100000</MaxUnits><MaxUnitsPerPlayer>10000</MaxUnitsPerPlayer>"), errors);
        Assert.IsTrue(errors.Exists(e => e.Contains("MaxUnitsPerPlayer")), string.Join("; ", errors));
    }

    [Test]
    public void ValidXml_ParsesWithoutErrors()
    {
        var errors = new List<string>();
        GameConfigData c = ConfigParser.Parse(ValidXml, errors);

        Assert.That(errors, Is.Empty);
        Assert.That(c.Resources.StartingResources, Is.EqualTo(1000f));
        Assert.That(c.Resources.DecayPercentPerSecond, Is.EqualTo(5f));
        Assert.That(c.Match.Scene, Is.EqualTo("Map_2"));
        Assert.That(c.GetUnit(UnitType.Tank).Range, Is.EqualTo(5f));
        Assert.That(c.GetBuilding(BuildingType.Barracks).UpfrontCost, Is.EqualTo(200f));
        Assert.That(c.GetBuilding(BuildingType.Base).Size.x, Is.EqualTo(3));
    }

    private static List<string> ErrorsOf(string xml)
    {
        var errors = new List<string>();
        ConfigParser.Parse(xml, errors);
        return errors;
    }

    [Test]
    public void TheDevelopAndBacklineSectionsAreRead()
    {
        var errors = new List<string>();
        GameConfigData g = ConfigParser.Parse(ValidXml, errors);
        Assert.That(errors, Is.Empty, string.Join("\n", errors));
        Assert.That(g.Ai.Commander.Develop.Candidates, Is.EqualTo(2));
        Assert.That(g.Ai.Commander.Develop.LevelRef, Is.EqualTo(6f));
        Assert.That(g.Ai.Commander.Develop.ForwardRatio, Is.EqualTo(0.75f));
        Assert.That(g.Ai.Commander.Backline.Units[UnitType.Artillery], Is.EqualTo(0.8f));
        Assert.That(g.Ai.Commander.Backline.Units.ContainsKey(UnitType.Tank), Is.False);
        Assert.That(g.Ai.Commander.Backline.TrailTiles, Is.EqualTo(6f));
    }

    [Test]
    public void BacklineDistanceIsRefusedByName()
    {
        List<string> errors = ErrorsOf(ValidXml.Replace("<SpotterLead>", "<BacklineDistance>6</BacklineDistance><SpotterLead>"));
        Assert.That(errors.Any(e => e.Contains("BacklineDistance") && e.Contains("TrailTiles")), Is.True, string.Join("\n", errors));
    }

    [Test]
    public void ABacklineShareOutsideZeroToOneIsRefused()
    {
        List<string> errors = ErrorsOf(ValidXml.Replace("<Units>Artillery:0.8 Sniper:0.8</Units>", "<Units>Artillery:1.5</Units>"));
        Assert.That(errors.Any(e => e.Contains("<Units> share")), Is.True, string.Join("\n", errors));
    }

    [Test]
    public void AStyleLeansOnDevelopKindsByName()
    {
        const string rusher = "<Style name=\"Rusher\"><FirstProducer>";
        var errors = new List<string>();
        GameConfigData g = ConfigParser.Parse(ValidXml.Replace(rusher, rusher.Replace("<FirstProducer>", "") + "<Lean><Develop><Defences>2</Defences></Develop></Lean><FirstProducer>"), errors);
        Assert.That(errors, Is.Empty, string.Join("\n", errors));
        Assert.That(g.Ai.Styles.Values.Any(s => s.DevelopLeanOf(0) == 2f), Is.True);
        List<string> bad = ErrorsOf(ValidXml.Replace(rusher, rusher.Replace("<FirstProducer>", "") + "<Lean><Develop><Walls>2</Walls></Develop></Lean><FirstProducer>"));
        Assert.That(bad.Any(e => e.Contains("Walls")), Is.True, string.Join("\n", bad));
    }

    [Test]
    public void CommanderMethodsMustBeExactlyTheKnownMethods()
    {
        var unknown = new List<string>();
        ConfigParser.Parse(ValidXml.Replace(@"<Method name=""Defend.Recall"">1</Method>", @"<Method name=""Defend.Recall"">1</Method><Method name=""Defend.Pray"">1</Method>"), unknown);
        Assert.That(unknown, Has.Some.Contains("Defend.Pray"), "an unknown method name is an error");

        var missing = new List<string>();
        ConfigParser.Parse(ValidXml.Replace(@"<Method name=""DestroyBase.Siege"">1</Method>", ""), missing);
        Assert.That(missing, Has.Some.Contains("DestroyBase.Siege"), "a method missing from the list is an error");

        var bad = new List<string>();
        ConfigParser.Parse(ValidXml.Replace(@"<Method name=""Defend.Hold"">1</Method>", @"<Method name=""Defend.Hold"">lots</Method>"), bad);
        Assert.That(bad.FindAll(e => e.Contains("Defend.Hold")).Count, Is.EqualTo(1), "a bad weight is reported once, not again as missing");

        var clear = new List<string>();
        ConfigParser.Parse(ValidXml.Replace("<DefendClearSeconds>15</DefendClearSeconds>", ""), clear);
        Assert.That(clear, Has.Some.Contains("DefendClearSeconds"), "DefendClearSeconds is required");
    }

    [Test]
    public void ShippedConfig_HasEverySiegeValueAndType()
    {
        ConfigLoader.ResetForTests();
        GameConfigData c = ConfigLoader.LoadConfig();
        Assert.IsTrue(ConfigLoader.IsValid);
        Assert.Greater(c.Siege.BuildPower, 0f);
        Assert.Greater(c.Siege.WorkReach, 0f);
        Assert.That(c.Siege.DemolishRefund, Is.InRange(0f, 1f), "a completed building refunds a share of its cost, never more than it");
        Assert.Greater(c.Siege.DigTime, 0f);
        Assert.Greater(c.Siege.WallHealth, 0);
        Assert.Greater(c.Siege.MaxWallLine, 0);
        Assert.Greater(c.Siege.BlastRadius, 0f);
        Assert.Greater(c.Siege.RadarAlertCooldownSeconds, 0f);
        Assert.AreEqual(0, c.GetUnit(UnitType.Builder).Damage, "Builders don't attack");
        Assert.AreEqual(1, c.GetBuilding(BuildingType.Mine).Width);
        Assert.AreEqual(0f, c.GetBuilding(BuildingType.Mine).Sight, "a bomb is never a sight source");
        Assert.Greater(c.GetBuilding(BuildingType.Radar).Sight, c.GetBuilding(BuildingType.Base).Sight);
        Assert.Greater(c.Damage.Multiplier(UnitType.Digger, TargetClass.Wall), c.Damage.Multiplier(UnitType.Digger, TargetClass.LightUnit));
    }

    [Test]
    public void MissingSiegeSection_IsAnError()
    {
        var errors = new List<string>();
        ConfigParser.Parse(Regex.Replace(ValidXml, "<Siege>.*?</Siege>", "", RegexOptions.Singleline), errors);
        Assert.That(errors, Has.Some.Contains("Siege"));
    }

    [Test]
    public void MissingBuildingType_IsAnError()
    {
        var errors = new List<string>();
        ConfigParser.Parse(ValidXml.Replace(@"type=""Miner""", @"type=""Ignored"""), errors);

        Assert.That(errors, Has.Some.Contains("Miner"));
        Assert.That(errors, Has.Some.Contains("Ignored"));
    }

    [Test]
    public void MissingField_IsAnError()
    {
        var errors = new List<string>();
        ConfigParser.Parse(ValidXml.Replace("<Range>5</Range>", ""), errors);

        Assert.That(errors, Has.Some.Contains("Range"));
    }

    [Test]
    public void NonNumericValue_IsAnError()
    {
        var errors = new List<string>();
        ConfigParser.Parse(ValidXml.Replace("<Health>100</Health>", "<Health>lots</Health>"), errors);

        Assert.That(errors, Has.Some.Contains("Health"));
    }

    [Test]
    public void NegativeCost_IsAnError()
    {
        var errors = new List<string>();
        ConfigParser.Parse(ValidXml.Replace("<UpfrontCost>50</UpfrontCost><RunningCost>2</RunningCost>", "<UpfrontCost>-1</UpfrontCost><RunningCost>2</RunningCost>"), errors);

        Assert.That(errors, Has.Some.Contains("UpfrontCost"));
    }

    [Test]
    public void ParsingIgnoresMachineCulture()
    {
        CultureInfo previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");
            var errors = new List<string>();
            GameConfigData c = ConfigParser.Parse(ValidXml.Replace("<MiningRate>10</MiningRate>", "<MiningRate>2.5</MiningRate>"), errors);

            Assert.That(errors, Is.Empty);
            Assert.That(c.Resources.MiningRate, Is.EqualTo(2.5f));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Test]
    public void MalformedXml_IsAnError()
    {
        var errors = new List<string>();
        ConfigParser.Parse("<GameConfig><Resources>", errors);

        Assert.That(errors, Is.Not.Empty);
    }

    [Test]
    public void ShippedGameConfig_IsValid()
    {
        var errors = new List<string>();
        ConfigParser.Parse(File.ReadAllText("Assets/Resources/GameConfig.xml"), errors);

        Assert.That(errors, Is.Empty, string.Join("\n", errors));
    }

    /// <summary>
    /// v0.21.3 final review I1: every champion a tune spec (<c>tools/ai-tune*.json</c>) plays still loads, merged into the
    /// shipped config as <c>tools/ai-champion.js merge</c> does (its &lt;Ai&gt; block swapped in) and parsed as
    /// <c>-benchChampion</c> parses it.
    /// </summary>
    [Test]
    public void TheTuneSpecsChampionsLoad()
    {
        string config = File.ReadAllText("Assets/Resources/GameConfig.xml");
        var names = new SortedSet<string>();
        foreach (string spec in Directory.GetFiles("tools", "ai-tune*.json"))
            foreach (Match m in Regex.Matches(File.ReadAllText(spec), "\"champion\"\\s*:\\s*\"([^\"]+)\""))
                names.Add(m.Groups[1].Value);
        Assert.That(names, Does.Contain("v0213-0"));
        foreach (string name in names)
        {
            string champion = File.ReadAllText(Path.Combine("tools", "ai-champion", name + ".xml")).Trim();
            int start = config.IndexOf("<Ai>", System.StringComparison.Ordinal), end = config.IndexOf("</Ai>", System.StringComparison.Ordinal) + "</Ai>".Length;
            var errors = new List<string>();
            ConfigParser.Parse(config.Substring(0, start) + champion + config.Substring(end), errors);
            Assert.That(errors, Is.Empty, $"champion {name}:\n" + string.Join("\n", errors));
        }
    }

    [Test]
    public void ParsesV04Sections()
    {
        var errors = new List<string>();
        GameConfigData c = ConfigParser.Parse(ValidXml, errors);
        Assert.That(errors, Is.Empty);
        Assert.AreEqual(1024, c.Match.Map.Size);
        Assert.AreEqual(20, c.Simulation.TickRate);
        Assert.AreEqual(0.05f, c.Simulation.TickSeconds, 1e-6f);
        Assert.AreEqual(8, c.Simulation.TargetSearchSliceTicks);
        Assert.AreEqual(4, c.Replication.CorrectionIntervalTicks);
        Assert.AreEqual(0.35f, c.GetUnit(UnitType.Tank).Radius, 1e-6f);
        Assert.AreEqual(0.5f, c.Damage.Multiplier(UnitType.Tank, TargetClass.Wall), 1e-6f);
    }

    [TestCase("<TickRate>0</TickRate>", "TickRate")]
    [TestCase("<HashCellSize>1</HashCellSize>", "HashCellSize")]
    [TestCase("<Size>100</Size>", "Size")]          // map sizes are 0 (scene) or 128..4096
    [TestCase("<DeltaScale>200</DeltaScale>", "DeltaScale")] // the header keeps 7 bits
    public void RejectsOutOfRangeV04Values(string replacement, string field)
    {
        string xml = Regex.Replace(ValidXml, $"<{field}>[^<]*</{field}>", replacement);
        var errors = new List<string>();
        ConfigParser.Parse(xml, errors);
        Assert.That(errors, Has.Some.Contains(field));
    }

    [Test]
    public void OrdersMaxQueuedParses()
    {
        var errors = new List<string>();
        GameConfigData c = ConfigParser.Parse(ValidXml, errors);
        Assert.That(errors, Is.Empty);
        Assert.AreEqual(4, c.Orders.MaxQueued);
        Assert.AreEqual(24, c.Orders.MaxDigArea);
    }

    [Test]
    public void ParsesTheV016Blocks()
    {
        var errors = new List<string>();
        GameConfigData c = ConfigParser.Parse(ValidXml, errors);
        Assert.That(errors, Is.Empty);
        Assert.AreEqual(1.5f, c.TargetLines.HoldSeconds);
        Assert.AreEqual(200, c.TargetLines.Max);
        Assert.AreEqual(2f, c.AttackOrder.RepathTiles);
        Assert.AreEqual(0.5f, c.AttackOrder.RepathSeconds);
        Assert.AreEqual(64, c.RangeRings.Max);
        Assert.AreEqual(0.8f, c.RangeRings.MergeOverlap);
        Assert.AreEqual(10f, c.Summary.SampleSeconds);
        Assert.AreEqual(360, c.Summary.MaxPoints);
        Assert.AreEqual(32, c.Summary.FightCellTiles);
        Assert.AreEqual(20f, c.Summary.FightWindowSeconds);
        Assert.AreEqual(600f, c.Summary.FightMinWorth);
        Assert.AreEqual(30, c.Summary.MaxFights);
        Assert.AreEqual(0.1f, c.Bomber.LastGaspHealth);
        Assert.AreEqual(4, c.Bomber.ChainPasses);
        Assert.AreEqual(6f, c.Bomber.LeapReach);
        Assert.AreEqual(0.6f, c.Bomber.LeapSeconds);
        Assert.AreEqual(5f, c.Bomber.ArmyTiles);
        Assert.AreEqual(1f, c.Combat.MinHit);
        Assert.AreEqual(6f, c.Burn.Dps);
        Assert.AreEqual(0.5f, c.Burn.HeavyUnit);
        Assert.AreEqual(14f, c.Artillery.ShellSpeed);
        Assert.IsTrue(c.Artillery.LeadAim);
        Assert.AreEqual(2f, c.Sniper.AimSeconds);
        Assert.AreEqual(512, c.Effects.MaxFires);
        Assert.AreEqual(1f, c.Replays.FogSeconds);
        Assert.AreEqual(5f, c.Replays.MarkerLeadSeconds);
        Assert.AreEqual(16, c.MinimapCombat.CellTiles);
        Assert.AreEqual(3f, c.MinimapCombat.QuietSeconds);
        Assert.AreEqual(8, c.PlacementMinimap.MarkerPixels);
        Assert.AreEqual(1.2f, c.Formation.Spacing);
        Assert.AreEqual(20f, c.Formation.LostTiles);
        Assert.AreEqual(8f, c.AutoWork.Radius);
        Assert.AreEqual(10, c.AutoWork.SliceTicks);
    }

    [TestCase("<Spacing>1.2</Spacing>", "<Spacing>0</Spacing>")]
    [TestCase("<RepairBelow>0.9</RepairBelow>", "<RepairBelow>1.5</RepairBelow>")]
    public void RefusesOutOfRangeV016Values(string good, string bad)
    {
        var errors = new List<string>();
        ConfigParser.Parse(ValidXml.Replace(good, bad), errors);
        Assert.That(errors, Is.Not.Empty);
    }

    [Test]
    public void GameConfigResourceParsesWithoutErrors()
    {
        UnityEngine.TextAsset xml = UnityEngine.Resources.Load<UnityEngine.TextAsset>("GameConfig");
        Assert.That(xml, Is.Not.Null, "Resources/GameConfig.xml must be included in the build");
        var errors = new List<string>();
        ConfigParser.Parse(xml.text, errors);
        Assert.That(errors, Is.Empty, string.Join("\n", errors));
    }

    [TestCase("<MaxDigArea>0</MaxDigArea>")]
    [TestCase("<MaxDigArea>65</MaxDigArea>")]
    [TestCase("")]
    public void OrdersMaxDigAreaRequiredAndInRange(string replacement)
    {
        string xml = Regex.Replace(ValidXml, "<MaxDigArea>[^<]*</MaxDigArea>", replacement);
        var errors = new List<string>();
        ConfigParser.Parse(xml, errors);
        Assert.That(errors, Has.Some.Contains("MaxDigArea"));
    }

    [TestCase("<MaxQueued>-1</MaxQueued>")]
    [TestCase("<MaxQueued>517</MaxQueued>")]
    [TestCase("")]
    public void OrdersMaxQueuedRequiredAndInRange(string replacement)
    {
        string xml = Regex.Replace(ValidXml, "<MaxQueued>[^<]*</MaxQueued>", replacement);
        var errors = new List<string>();
        ConfigParser.Parse(xml, errors);
        Assert.That(errors, Has.Some.Contains("MaxQueued"));
    }

    [Test]
    public void DiplomacyCooldownParses()
    {
        var errors = new List<string>();
        GameConfigData c = ConfigParser.Parse(ValidXml, errors);
        Assert.That(errors, Is.Empty);
        Assert.AreEqual(2f, c.Diplomacy.ChangeCooldownSeconds, 1e-6f);
    }

    [Test]
    public void AlertsParse()
    {
        var errors = new List<string>();
        GameConfigData c = ConfigParser.Parse(ValidXml, errors);
        Assert.That(errors, Is.Empty);
        Assert.AreEqual(10f, c.Alerts.ThrottleSeconds, 1e-6f);
        Assert.AreEqual(32, c.Alerts.AreaTiles);
        Assert.AreEqual(8f, c.Alerts.ShowSeconds, 1e-6f);
    }

    [Test]
    public void AudioParse()
    {
        var errors = new List<string>();
        GameConfigData c = ConfigParser.Parse(ValidXml, errors);
        Assert.That(errors, Is.Empty);
        Assert.AreEqual(3, c.Audio.BattleDeathsPerSecond);
        Assert.AreEqual(20f, c.Audio.BattleHoldSeconds, 1e-6f);
    }

    [TestCase("<BattleDeathsPerSecond>0</BattleDeathsPerSecond>", "BattleDeathsPerSecond")]
    [TestCase("", "BattleHoldSeconds")]
    public void AudioRequiredAndInRange(string replacement, string field)
    {
        string xml = Regex.Replace(ValidXml, $"<{field}>[^<]*</{field}>", replacement);
        var errors = new List<string>();
        ConfigParser.Parse(xml, errors);
        Assert.That(errors, Has.Some.Contains(field));
    }

    [Test]
    public void ReplaysEnabledOutOfRangeIsRefused()
    {
        string xml = Regex.Replace(ValidXml, "<Enabled>[^<]*</Enabled>", "<Enabled>2</Enabled>");
        var errors = new List<string>();
        ConfigParser.Parse(xml, errors);
        Assert.That(errors, Has.Some.Contains("Enabled"));
    }

    [TestCase("<AreaTiles>0</AreaTiles>", "AreaTiles")]
    [TestCase("<ShowSeconds>0</ShowSeconds>", "ShowSeconds")]
    [TestCase("", "AreaTiles")]
    public void AlertsRequiredAndInRange(string replacement, string field)
    {
        string xml = Regex.Replace(ValidXml, $"<{field}>[^<]*</{field}>", replacement);
        var errors = new List<string>();
        ConfigParser.Parse(xml, errors);
        Assert.That(errors, Has.Some.Contains(field));
    }

    [TestCase("<ChangeCooldownSeconds>-1</ChangeCooldownSeconds>")]
    [TestCase("<ChangeCooldownSeconds>61</ChangeCooldownSeconds>")]
    [TestCase("")]
    public void DiplomacyCooldownRequiredAndInRange(string replacement)
    {
        string xml = Regex.Replace(ValidXml, "<ChangeCooldownSeconds>[^<]*</ChangeCooldownSeconds>", replacement);
        var errors = new List<string>();
        ConfigParser.Parse(xml, errors);
        Assert.That(errors, Has.Some.Contains("ChangeCooldownSeconds"));
    }

    [Test]
    public void UnknownDamageTableTypesAreErrors()
    {
        string xml = ValidXml.Replace("attacker=\"Tank\" target=\"Wall\"", "attacker=\"Ship\" target=\"Wall\"");
        var errors = new List<string>();
        ConfigParser.Parse(xml, errors);
        Assert.That(errors, Has.Some.Contains("Ship"));
    }

    // ---- v0.13 Bastion ----

    private const string TurretWeapon = "<Damage>8</Damage><Range>7</Range><AttackInterval>0.4</AttackInterval>";

    [Test]
    public void BuildingWeaponsAndTheJamParse()
    {
        var errors = new List<string>();
        GameConfigData c = ConfigParser.Parse(ValidXml, errors);
        Assert.That(errors, Is.Empty);
        BuildingConfig turret = c.GetBuilding(BuildingType.GunTurret);
        Assert.AreEqual((8, 7f, 0.4f), (turret.Damage, turret.Range, turret.AttackInterval));
        Assert.IsTrue(turret.IsAttacker);
        Assert.IsFalse(c.GetBuilding(BuildingType.Jammer).IsAttacker, "no weapon block: not an attacker");
        Assert.AreEqual(0, c.GetBuilding(BuildingType.Radar).Damage);
        Assert.AreEqual((12f, 3f), (c.Siege.JamRadius, c.Siege.JamSight));
    }

    [TestCase("<Damage>8</Damage><Range>7</Range>")]
    [TestCase("<Damage>8</Damage>")]
    [TestCase("<Range>7</Range><AttackInterval>0.4</AttackInterval>")]
    public void APartialWeaponBlockIsAnError(string partial)
    {
        var errors = new List<string>();
        ConfigParser.Parse(ValidXml.Replace(TurretWeapon, partial), errors);
        Assert.That(errors, Has.Some.Matches<string>(e => e.Contains("GunTurret") && e.Contains("all of")));
    }

    [TestCase("<Damage>8</Damage><Range>0</Range><AttackInterval>0.4</AttackInterval>", "Range")]
    [TestCase("<Damage>8</Damage><Range>7</Range><AttackInterval>0</AttackInterval>", "AttackInterval")]
    [TestCase("<Damage>8</Damage><Range>-1</Range><AttackInterval>0.4</AttackInterval>", "Range")]
    public void AnAttackerNeedsAPositiveRangeAndInterval(string weapon, string field)
    {
        var errors = new List<string>();
        ConfigParser.Parse(ValidXml.Replace(TurretWeapon, weapon), errors);
        Assert.That(errors, Has.Some.Contains(field));
    }

    [Test]
    public void AZeroDamageWeaponIsNotAnAttacker()
    {
        var errors = new List<string>();
        string xml = ValidXml.Replace(TurretWeapon, "<Damage>0</Damage><Range>0</Range><AttackInterval>0</AttackInterval>");
        xml = Regex.Replace(xml, @"<Entry attacker=""GunTurret""[^>]*>[^<]*</Entry>", "");
        GameConfigData c = ConfigParser.Parse(xml, errors);
        Assert.That(errors, Is.Empty);
        Assert.IsFalse(c.GetBuilding(BuildingType.GunTurret).IsAttacker);
    }

    [Test]
    public void ABuildingAttackerWithoutATableRowIsAnError()
    {
        var errors = new List<string>();
        ConfigParser.Parse(Regex.Replace(ValidXml, @"<Entry attacker=""GunTurret""[^>]*>[^<]*</Entry>", ""), errors);
        Assert.That(errors, Has.Some.Contains("building attacker GunTurret"));
    }

    [Test]
    public void ARowForABuildingThatDoesNotAttackIsAnError()
    {
        var errors = new List<string>();
        ConfigParser.Parse(ValidXml.Replace("<DamageTable>", @"<DamageTable><Entry attacker=""Jammer"" target=""Unit"">1</Entry>"), errors);
        Assert.That(errors, Has.Some.Matches<string>(e => e.Contains("Jammer") && e.Contains("does not attack")));
    }

    [Test]
    public void TheUnitShorthandWorksForBuildingRowsAndAnExplicitClassWins()
    {
        var errors = new List<string>();
        GameConfigData c = ConfigParser.Parse(ValidXml, errors); // GunTurret: "Unit" 1.5, then HeavyUnit 0.4
        Assert.That(errors, Is.Empty);
        Assert.AreEqual(1.5f, c.Damage.Multiplier(BuildingType.GunTurret, TargetClass.LightUnit), 1e-6f);
        Assert.AreEqual(0.4f, c.Damage.Multiplier(BuildingType.GunTurret, TargetClass.HeavyUnit), 1e-6f, "the explicit class beats the shorthand");
        Assert.AreEqual(0.5f, c.Damage.Multiplier(BuildingType.GunTurret, TargetClass.Wall), 1e-6f);
        Assert.AreEqual(1f, c.Damage.Multiplier(UnitType.Scout, TargetClass.LightUnit), "building rows don't touch unit rows");
    }

    [TestCase("<JamSight>12</JamSight>", "JamSight")]  // not less than the radius
    [TestCase("<JamSight>0</JamSight>", "JamSight")]
    [TestCase("", "JamSight")]
    public void JamSightIsRequiredAndBelowTheRadius(string replacement, string field)
    {
        var errors = new List<string>();
        ConfigParser.Parse(Regex.Replace(ValidXml, "<JamSight>[^<]*</JamSight>", replacement), errors);
        Assert.That(errors, Has.Some.Contains(field));
    }

    [TestCase("<JamRadius>0</JamRadius>")]
    [TestCase("")]
    public void JamRadiusIsRequiredAndPositive(string replacement)
    {
        var errors = new List<string>();
        ConfigParser.Parse(Regex.Replace(ValidXml, "<JamRadius>[^<]*</JamRadius>", replacement), errors);
        Assert.That(errors, Has.Some.Contains("JamRadius"));
    }

    // ---------- v0.14 AI ----------

    [Test]
    public void AiBlockParses()
    {
        var errors = new List<string>();
        GameConfigData c = ConfigParser.Parse(ValidXml, errors);
        Assert.That(errors, Is.Empty);
        Assert.That(c.Ai.Callsigns, Has.Length.EqualTo(9));
        Assert.That(c.Ai.Callsigns[0], Is.EqualTo("Cmdr. A"));
        Assert.That(c.Ai.GetDifficulty(AiDifficulty.Hard).ThinkSeconds, Is.EqualTo(0.25f));
        Assert.That(c.Ai.GetDifficulty(AiDifficulty.Hard).BuildingCounterWeight, Is.EqualTo(1f), "Hard counters buildings fully");
        Assert.That(c.Ai.GetDifficulty(AiDifficulty.Easy).BuildingCounterWeight, Is.EqualTo(1f), "so does Easy: difficulties differ only in speed and mistakes");
        Assert.That(c.Ai.GetDifficulty(AiDifficulty.Normal).KeepsUpkeepPaid, Is.True);
        Assert.That(c.Ai.Dials[AiDifficulty.Easy].Mistakes, Is.EqualTo(0.25f));
        Assert.That(c.Ai.Policy.AttackAdvantage, Is.EqualTo(1.3f));
        Assert.That(c.Ai.GetDifficulty(AiDifficulty.Easy).Peace, Is.EqualTo(AiPeace.WhenLosingOrThirdParty), "peace is the policy's");
        AiStyleConfig turtle = c.Ai.GetStyle(AiStyle.Turtle);
        Assert.That(turtle.FirstProducer, Is.EqualTo(BuildingType.Barracks));
        Assert.That(c.Ai.GetDifficulty(AiDifficulty.Hard).ActionsPerMinute, Is.EqualTo(300));
        Assert.That(c.Ai.Commander.Ambitions.Survive.RecoverSeconds, Is.EqualTo(90f), "v0.21.3: RecoverSeconds moved to <Survive>");
        Assert.That(c.Ai.Layout.CorridorWidth, Is.EqualTo(3));
        Assert.That(c.Ai.Defence.ResponseAdvantage, Is.EqualTo(1.3f));
        Assert.That(turtle.ArmyMix[UnitType.Artillery], Is.EqualTo(4f));
        Assert.That(turtle.Producers[BuildingType.HeavyFactory], Is.EqualTo(2));
        Assert.That(c.Ai.Diplomacy.GrudgeSeconds, Is.EqualTo(180f));
        Assert.That(c.Ai.Concede.Ratio, Is.EqualTo(0.1f));
        Assert.That(c.Lobby.Visibility, Is.EqualTo(LobbyVisibility.Friends));
        Assert.Throws<KeyNotFoundException>(() => c.Ai.GetDifficulty(AiDifficulty.Scripted), "Scripted has no settings");
        Assert.Throws<KeyNotFoundException>(() => c.Ai.GetStyle(AiStyle.Random), "Random is resolved before use");
    }

    [TestCase("Easy")]
    [TestCase("Normal")]
    [TestCase("Hard")]
    public void AMissingDifficultyIsAnError(string name)
    {
        var errors = new List<string>();
        ConfigParser.Parse(Regex.Replace(ValidXml, $"<Difficulty name=\"{name}\">.*?</Difficulty>", ""), errors);
        Assert.That(errors, Has.Some.Contains($"missing <Difficulty name=\"{name}\">"));
    }

    [TestCase("Rusher")]
    [TestCase("Turtle")]
    [TestCase("Expander")]
    [TestCase("Balanced")]
    public void AMissingStyleIsAnError(string name)
    {
        var errors = new List<string>();
        ConfigParser.Parse(Regex.Replace(ValidXml, $"<Style name=\"{name}\">.*?</Style>", ""), errors);
        Assert.That(errors, Has.Some.Contains($"missing <Style name=\"{name}\">"));
    }

    [TestCase("<Difficulty name=\"Easy\">", "<Difficulty name=\"Scripted\">", "unknown difficulty")]
    [TestCase("<Style name=\"Rusher\">", "<Style name=\"Random\">", "unknown style")]
    [TestCase("<Peace>WhenLosingOrThirdParty</Peace>", "<Peace>Sometimes</Peace>", "Peace")]
    [TestCase("<Mistakes>0.25</Mistakes>", "", "Mistakes")]
    [TestCase("<Retreats>1</Retreats>", "<Retreats>2</Retreats>", "Retreats")]
    [TestCase("<GoodTrade>1.5</GoodTrade>", "<GoodTrade>0.5</GoodTrade>", "GoodTrade")]
    [TestCase("<EconomyShare>0.4</EconomyShare>", "<EconomyShare>1</EconomyShare>", "EconomyShare")]
    [TestCase("<FirstProducer>Barracks</FirstProducer>", "<FirstProducer>Barracks</FirstProducer><Raids>1</Raids>", "removed in v0.21.3")]
    [TestCase("<ActionsPerMinute><At0>30</At0>", "<ActionsPerMinute><At0>0</At0>", "ActionsPerMinute")]
    [TestCase("<ArmyMix>Scout:2 Tank:6</ArmyMix>", "<ArmyMix>Builder:2</ArmyMix>", "ArmyMix")]
    [TestCase("<ArmyMix>Scout:2 Tank:6</ArmyMix>", "<ArmyMix>Tank:0</ArmyMix>", "ArmyMix")]
    [TestCase("<ArmyMix>Scout:2 Tank:6</ArmyMix>", "<ArmyMix>Tank</ArmyMix>", "ArmyMix")]
    [TestCase("<ArmyMix>Scout:2 Tank:6</ArmyMix>", "<ArmyMix>Heavy:2 Sniper:1</ArmyMix>", "no unit of its <FirstProducer>")]
    [TestCase("<Producers>Barracks:2 HeavyFactory:1</Producers>", "<Producers>Miner:2</Producers>", "Producers")]
    [TestCase("<Producers>Barracks:2 HeavyFactory:1</Producers>", "<Producers>Barracks:1.5</Producers>", "Producers")]
    [TestCase("<FirstProducer>Barracks</FirstProducer>", "<FirstProducer>Miner</FirstProducer>", "FirstProducer")]
    [TestCase("<FirstProducer>Barracks</FirstProducer>", "<FirstProducer>Barracks</FirstProducer><BuildOrder>Miner</BuildOrder>", "BuildOrder")]
    [TestCase("<FirstProducer>Barracks</FirstProducer>", "<FirstProducer>Barracks</FirstProducer><Lean><Ambitions><Survive>11</Survive></Ambitions></Lean>", "Survive")]
    [TestCase("<FirstProducer>Barracks</FirstProducer>", "<FirstProducer>Barracks</FirstProducer><Lean><Ambitions><Greed>1</Greed></Ambitions></Lean>", "Greed")]
    [TestCase("<FirstProducer>Barracks</FirstProducer>", "<FirstProducer>Barracks</FirstProducer><Opening><Eliminate>-1</Eliminate></Opening>", "Eliminate")]
    [TestCase("<CorridorWidth>3</CorridorWidth>", "", "CorridorWidth")]
    [TestCase("<GrudgeSeconds>180</GrudgeSeconds>", "", "GrudgeSeconds")]
    [TestCase("<Ratio>0.1</Ratio>", "<Ratio>2</Ratio>", "Ratio")]
    [TestCase("<Visibility>Friends</Visibility>", "<Visibility>Everyone</Visibility>", "Visibility")]
    [TestCase("<Visibility>Friends</Visibility>", "", "Visibility")]
    [TestCase("<QueueBatch>10</QueueBatch>", "<QueueBatch>7</QueueBatch>", "QueueBatch")]
    [TestCase("<QueueBatch>10</QueueBatch>", "", "QueueBatch")]
    [TestCase("<CounterShift>0.5</CounterShift>", "<CounterShift>1.5</CounterShift>", "CounterShift")]
    [TestCase("<BaseRadius>24</BaseRadius>", "<BaseRadius>0</BaseRadius>", "BaseRadius")]
    [TestCase("<HoldsChokes>0</HoldsChokes>", "<HoldsChokes>2</HoldsChokes>", "HoldsChokes")]
    [TestCase("<DigsPastWalls>1</DigsPastWalls>", "", "DigsPastWalls")]
    [TestCase("<Counter seen=\"Heavy\">Sniper:2 Artillery:2</Counter>", "<Counter seen=\"Heavy\">Builder:2</Counter>", "combat unit")]
    [TestCase("<Counter seen=\"Heavy\">Sniper:2 Artillery:2</Counter>", "<Counter seen=\"Castle\">Sniper:2</Counter>", "not a unit type")]
    [TestCase("<Counter building=\"HeavyFactory\">Sniper:2</Counter>", "<Counter>Sniper:2</Counter>", "exactly one")]
    [TestCase("<Counter building=\"HeavyFactory\">Sniper:2</Counter>", "<Counter building=\"HeavyFactory\">Sniper:0</Counter>", "weight")]
    [TestCase("<Mistakes>0.25</Mistakes></Difficulty>", "<Mistakes>0.25</Mistakes><Mind><Insight>0.2</Insight></Mind></Difficulty>", "is gone")]
    [TestCase("<Mistakes>0.25</Mistakes></Difficulty>", "<Mistakes>0.25</Mistakes><Peace>Always</Peace></Difficulty>", "is gone")]
    [TestCase("<Mistakes>0.25</Mistakes></Difficulty>", "<Mistakes>0.25</Mistakes><ThinkSeconds>1</ThinkSeconds></Difficulty>", "is gone")]
    [TestCase("<OpenSeconds>180</OpenSeconds>", "<OpenSeconds>180</OpenSeconds><StrategySeconds>5</StrategySeconds>", "goals replace it")]
    // v0.21.3: the old decision path's elements are refused, RecoverSeconds named where it went.
    [TestCase("<OpenSeconds>180</OpenSeconds>", "<OpenSeconds>180</OpenSeconds><TimelineLength>8</TimelineLength>", "removed in v0.21.3")]
    [TestCase("<OpenSeconds>180</OpenSeconds>", "<OpenSeconds>180</OpenSeconds><RecoverSeconds>90</RecoverSeconds>", "moved to <Commander><Ambitions><Survive>")]
    [TestCase("<GoalSeconds>3</GoalSeconds>", "<GoalSeconds>3</GoalSeconds><MaxGoals>6</MaxGoals>", "removed in v0.21.3")]
    [TestCase("<PostRadius>12</PostRadius>", "<PostRadius>12</PostRadius><MaxRaids>3</MaxRaids>", "removed in v0.21.3")]
    [TestCase("<Policy><Builders>7</Builders>", "<Policy><Builders>7</Builders><PunishFactor>0.75</PunishFactor>", "removed in v0.21.3")]
    [TestCase("<FirstProducer>Barracks</FirstProducer>", "<FirstProducer>Barracks</FirstProducer><ForwardProducers>2</ForwardProducers>", "removed in v0.21.3")]
    [TestCase("<Play><OptionRadius>18</OptionRadius>", "<Play><OptionRadius>18</OptionRadius><DefenceWeight>1</DefenceWeight>", "removed in v0.21.3")]
    [TestCase("<FirstProducer>Barracks</FirstProducer>", "<FirstProducer>Barracks</FirstProducer><Lean><Economy>1</Economy></Lean>", "removed in v0.21.3")]
    public void BadAiPlayValuesAreErrors(string from, string to, string expected) => BadAiValuesAreErrors(from, to, expected);

    /// <summary>
    /// v0.21.3 final review I1: the numbers nothing read any more are refused by name in their block (a stale config or
    /// champion fails loudly), one case per block and name.
    /// </summary>
    [TestCase("<FirstProducer>Barracks</FirstProducer>", "Expansions", "ExpandTiming", "HomeTurrets", "DefenceStart", "Jammers", "Mines", "Radar", "PostShare", "MaxWallLayers")]
    [TestCase("<TilesPerThink>262144</TilesPerThink>", "BreachCostScale")]
    [TestCase("<PostRadius>12</PostRadius>", "WallAhead")]
    [TestCase("<GoalSeconds>3</GoalSeconds>", "WallThreat", "StyleLean", "TechGain", "CutOffSeconds", "OtherLaneBonus")]
    [TestCase("<Play><OptionRadius>18</OptionRadius>", "CappedExpandResources", "LightTurretShare", "DefenceAfterSeconds", "RecallShare", "EarlyTurretSeconds")]
    [TestCase("<Policy><Builders>7</Builders>", "BuildersPerExpansion", "MaxExpansions", "ExpandAfterSeconds", "RescoutSeconds", "CounterAttackAdvantage",
        "TargetDistanceScale", "FinishAdvantage", "AvoidFactor", "RaidAdvantage", "RaidSeconds")]
    public void NumbersNothingReadAreRefused(string anchor, params string[] names)
    {
        string ai = Regex.Match(ValidXml, "<Ai>.*?</Ai>", RegexOptions.Singleline).Value;
        foreach (string name in names)
        {
            Assert.That(ai, Does.Not.Contain($"<{name}>"), $"the valid <Ai> no longer sets {name}");
            BadAiValuesAreErrors(anchor, $"{anchor}<{name}>1</{name}>", $"<{name}> was removed in v0.21.3 (nothing read it)");
        }
    }


    [Test]
    public void TheAiPlayAndCountersBlocksParse()
    {
        var errors = new List<string>();
        GameConfigData c = ConfigParser.Parse(ValidXml, errors);
        Assert.That(errors, Is.Empty, string.Join("\n", errors));
        Assert.That(c.Ai.Play.QueueBatch, Is.EqualTo(10));
        Assert.That(c.Ai.Play.BaseRadius, Is.EqualTo(24f));
        Assert.That(c.Ai.SeenCounters[UnitType.Heavy][UnitType.Sniper], Is.EqualTo(2f));
        Assert.That(c.Ai.BuildingCounters[BuildingType.HeavyFactory][UnitType.Sniper], Is.EqualTo(2f));
        Assert.That(c.Ai.GetDifficulty(AiDifficulty.Hard).DigsPastWalls, Is.True);
        errors.Clear();
        ConfigParser.Parse(Regex.Replace(ValidXml, "<Play>.*?</Play>", "", RegexOptions.Singleline), errors);
        Assert.That(errors, Has.Some.Contains("Play"), "the block is required");
    }

    [Test]
    public void ShippedConfigHasEveryAiPlayNumber()
    {
        ConfigLoader.ResetForTests();
        GameConfigData c = ConfigLoader.LoadConfig();
        Assert.That(ConfigLoader.IsValid, Is.True, string.Join("\n", ConfigLoader.Errors));
        Assert.That(c.Ai.GetStyle(AiStyle.Turtle).HoldsChokes, Is.True);
        Assert.That(c.Ai.SeenCounters.ContainsKey(UnitType.Heavy), Is.True, "Heavies seen: Snipers and Artillery (spec 5.5)");
        Assert.That(c.Ai.SeenCounters[UnitType.Heavy].ContainsKey(UnitType.Sniper) && c.Ai.SeenCounters[UnitType.Heavy].ContainsKey(UnitType.Artillery), Is.True);
        Assert.That(c.Ai.BuildingCounters.ContainsKey(BuildingType.HeavyFactory), Is.True, "a Heavy Factory ghost: anti-Heavy (Hard)");
        Assert.That(SpawnerRules.IsQueueStep(c.Ai.Play.QueueBatch), Is.True);
        ConfigLoader.ResetForTests();
    }

    public void BadAiValuesAreErrors(string from, string to, string expected)
    {
        var errors = new List<string>();
        Assert.That(ValidXml, Does.Contain(from), "the test's anchor");
        ConfigParser.Parse(ReplaceFirst(ValidXml, from, to), errors);
        Assert.That(errors, Has.Some.Contains(expected));
    }

    /// <summary>Nothing drew the smouldering wreck <c>&lt;Effects&gt;&lt;SmoulderSeconds&gt;</c> timed, so it is refused by name.</summary>
    [Test]
    public void SmoulderSecondsIsRefused()
    {
        Assert.That(ValidXml, Does.Not.Contain("<SmoulderSeconds>"), "the valid config no longer sets it");
        BadAiValuesAreErrors("<MaxFires>512</MaxFires>", "<MaxFires>512</MaxFires><SmoulderSeconds>8</SmoulderSeconds>", "<SmoulderSeconds> was removed (nothing read it)");
    }

    [Test]
    public void DuplicateCallsignsAreAnError()
    {
        var errors = new List<string>();
        ConfigParser.Parse(ValidXml.Replace("Maj. B,", "Cmdr. a,"), errors);
        Assert.That(errors, Has.Some.Contains("listed twice"));
    }

    [Test]
    public void TooFewCallsignsAreAnError()
    {
        var errors = new List<string>();
        ConfigParser.Parse(Regex.Replace(ValidXml, "<Callsigns>[^<]*</Callsigns>", "<Callsigns>Cmdr. A, Maj. B</Callsigns>"), errors);
        Assert.That(errors, Has.Some.Contains($"at least {ConfigParser.MinCallsigns}"));
    }

    [Test]
    public void ACallsignLongerThanANicknameIsAnError()
    {
        var errors = new List<string>();
        ConfigParser.Parse(ValidXml.Replace("Cmdr. A,", "Commander Alexandra Vasquez-Okafor,"), errors);
        Assert.That(errors, Has.Some.Contains("valid nickname"));
    }

    [Test]
    public void AMissingAiBlockIsAnError()
    {
        var errors = new List<string>();
        ConfigParser.Parse(Regex.Replace(ValidXml, "<Ai>.*?</Ai>", "", RegexOptions.Singleline), errors);
        Assert.That(errors, Has.Some.Contains("Missing <Ai> section"));
    }

    [Test]
    public void TheAiBrainBlockIsRequiredAndRangeChecked()
    {
        var errors = new List<string>();
        ConfigParser.Parse(Regex.Replace(ValidXml, "<Brain>.*?</Brain>", "", RegexOptions.Singleline), errors);
        Assert.That(errors, Has.Some.Contains("Brain"), "the block is required");
        errors.Clear();
        ConfigParser.Parse(Regex.Replace(ValidXml, "<ThreatRadius>[^<]*</ThreatRadius>", "<ThreatRadius>0</ThreatRadius>"), errors);
        Assert.That(errors, Has.Some.Contains("ThreatRadius"));
    }

    [Test]
    public void ShippedConfigHasTheAiSpecNumbers()
    {
        ConfigLoader.ResetForTests();
        GameConfigData c = ConfigLoader.LoadConfig();
        Assert.IsTrue(ConfigLoader.IsValid, string.Join("\n", ConfigLoader.Errors));
        Assert.That(c.Ai.Callsigns.Length, Is.GreaterThanOrEqualTo(ConfigParser.MinCallsigns));
        Assert.That(c.Ai.Callsigns, Does.Contain("Valkyrie")); // 2026-11-02 playtest: gamer tags (the owner's list of 2026-11-25)
        // The owner's dials (2026-11-30: Easy 1, Normal 2, Hard 5) through <Brain><Speed>: Easy plays at the old Hard's
        // speed, Normal and Hard at the action and plan-step caps, Hard thinking every tick.
        Assert.AreEqual((0.25f, 300, 0.5f), Row(c.Ai.GetDifficulty(AiDifficulty.Easy)));
        AiDifficultyConfig normalRow = c.Ai.GetDifficulty(AiDifficulty.Normal);
        Assert.AreEqual((0.0625f, 3000), (normalRow.ThinkSeconds, normalRow.ActionsPerMinute));
        Assert.AreEqual(0.04167f, normalRow.ReactionSeconds, 1e-4f);
        AiDifficultyConfig hardRow = c.Ai.GetDifficulty(AiDifficulty.Hard);
        Assert.AreEqual((0.05f, 3000), (hardRow.ThinkSeconds, hardRow.ActionsPerMinute));
        Assert.AreEqual(0f, hardRow.ReactionSeconds, 1e-4f);
        Assert.IsTrue(c.Ai.GetDifficulty(AiDifficulty.Easy).KeepsUpkeepPaid && c.Ai.GetDifficulty(AiDifficulty.Normal).KeepsUpkeepPaid && c.Ai.GetDifficulty(AiDifficulty.Hard).KeepsUpkeepPaid,
            "every difficulty plans its upkeep (AI overhaul §3.2)");
        Assert.AreEqual(0f, c.Ai.Dials[AiDifficulty.Hard].Mistakes, "Hard plays the policy with no mistakes");
        Assert.AreEqual((60f, 180f), (c.Ai.Diplomacy.PeaceSeconds, c.Ai.Diplomacy.GrudgeSeconds));
        Assert.AreEqual((10f, 60f, 0.1f), (c.Ai.Concede.MinMinutes, c.Ai.Concede.Seconds, c.Ai.Concede.Ratio));
        Assert.AreEqual((5f, 120f, 14f), (c.Ai.Brain.BudgetBurstSeconds, c.Ai.Brain.ProposalWaitSeconds, c.Ai.Brain.ThreatRadius));
        Assert.AreEqual((3000f, 0.25f, 0.5f), (c.Ai.Diplomacy.GiftSurplus, c.Ai.Diplomacy.GiftShare, c.Ai.Diplomacy.GiftPeaceFactor));
        foreach (AiStyle style in new[] { AiStyle.Rusher, AiStyle.Turtle, AiStyle.Expander, AiStyle.Balanced })
        {
            AiStyleConfig s = c.Ai.GetStyle(style);
            Assert.That(s.Producers.TryGetValue(s.FirstProducer, out int firsts) && firsts > 0, Is.True, $"{style} keeps its first producer");
            foreach (UnitType unit in s.ArmyMix.Keys)
            {
                bool made = false;
                foreach (var producer in s.Producers) if (producer.Value > 0 && SpawnerRules.MayProduce(producer.Key, unit)) made = true;
                Assert.IsTrue(made, $"{style} keeps a producer for every unit in its mix ({unit})");
            }
        }
        Assert.That(c.Lobby.Visibility, Is.EqualTo(LobbyVisibility.Friends), "Friends is today's behaviour and the default");
    }

    private static (float, int, float) Row(AiDifficultyConfig d) => (d.ThinkSeconds, d.ActionsPerMinute, d.ReactionSeconds);

    private static string ReplaceFirst(string text, string from, string to)
    {
        int at = text.IndexOf(from, System.StringComparison.Ordinal);
        return at < 0 ? text : text.Substring(0, at) + to + text.Substring(at + from.Length);
    }

    [Test]
    public void RichGemNumbersParse()
    {
        var errors = new List<string>();
        GameConfigData c = ConfigParser.Parse(ValidXml, errors);
        Assert.IsEmpty(errors);
        Assert.AreEqual(2.5f, c.Resources.RichGemMultiplier);
        Assert.AreEqual(375f, c.Siege.RichGemPayout);
        CollectionAssert.AreEqual(new[] { 8, 16 }, c.Match.Map.CentralRichGemTiles);
        Assert.AreEqual(0.15f, c.Match.Map.RichMinStartDistance);
    }

    [Test]
    public void CentralRichGemTilesNeedOneEntryPerLayoutSize()
    {
        var errors = new List<string>();
        ConfigParser.Parse(ValidXml.Replace("<CentralRichGemTiles>8 16</CentralRichGemTiles>", "<CentralRichGemTiles>8</CentralRichGemTiles>"), errors);
        Assert.That(errors, Has.Some.Contains("CentralRichGemTiles"));
    }
}
