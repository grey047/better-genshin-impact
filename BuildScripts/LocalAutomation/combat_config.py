"""Combat options for the local Zhongli-in-slot-2 team."""
import copy

SHIELD_REFRESH_SECONDS = "12"


def shield_priority_settings(existing):
    """Only replenish at actor boundaries; never interrupt Vesna's contiguous combo.

    AutoFightTask gates guardian priority on lastFightName != command.Name.
    Do not replace that gate with a background timer or per-command switching.
    """
    settings = copy.deepcopy(existing)
    settings.update(guardianAvatar='2', guardianAvatarHold=True, guardianCombatSkip=True)
    return settings


def farming_fight_settings(existing):
    settings = shield_priority_settings(existing)
    settings.update(enableCombatTargeting=True, lockLostWaitTime=1)
    finish = settings.setdefault('finishDetectConfig', {})
    finish.update(fastCheckEnabled=True, fastCheckParams='0.4',
                  blockCheckBeforeBattleSeconds=1,
                  paimonEndCheckEnabled=True, paimonEndCheckDelay=0.2)
    return settings
