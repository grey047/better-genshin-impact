"""The universal strategy's required options for the local world-farming group."""
import copy


def farming_fight_settings(existing):
    settings = copy.deepcopy(existing)
    settings.update(enableCombatTargeting=True, lockLostWaitTime=1,
                    guardianAvatar='2', guardianAvatarHold=True, guardianCombatSkip=True)
    finish = settings.setdefault('finishDetectConfig', {})
    finish.update(fastCheckEnabled=True, fastCheckParams='0.4',
                  blockCheckBeforeBattleSeconds=1,
                  paimonEndCheckEnabled=True, paimonEndCheckDelay=0.2)
    return settings
