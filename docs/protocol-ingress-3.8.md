# Entrée réseau Dofus 3.8

Le profil actif de `BestCrush.Network/protocol-map.json` cible **3.8.4.9**, build du 15 décembre 2026 à 07:46:07 UTC. Le profil couvre 37 messages, dont les 35 qui ont changé d’identifiant physique depuis la 3.8.4.8. La vérification sur trois connexions des 15 et 16 décembre a corrigé deux projections. L’identifiant du personnage se lit en `ctgj.1.1` dans la liste et en `ctfu.1.2.1` dans la sélection. Refaire le [contrôle de connexion](../BestCrush.Network/VALIDATION.md) à chaque changement de profil. Seul `cree` (banque) accepte un corps absent.

## Deux étapes distinctes

1. `ProtocolIngressAdapter` transforme les messages physiques du profil actif en contrats des services existants (inventaire, personnages, métiers, FM et élevage).
2. `ProtocolMap.NormalizeBody` conserve ensuite la normalisation déjà utilisée par les anciens décodeurs métier.

Le profil est une liste explicite : un message physique inconnu est rejeté, même si son nom ressemble à une ancienne clé métier. Les replays historiques contournent explicitement l'entrée 3.8 ; les fixtures physiques utilisent `rawProtocolInput: true`.

Les projections peuvent traverser ou construire une enveloppe et préservent les associations entre parents répétés. Elles copient les scalaires sans conversion. Une enveloppe source explicitement présente reste présente même si sa liste projetée est vide. Un contenu malformé rejette la projection entière. Les tailles, profondeurs et nombres de champs sont bornés par message ; le moteur ne conserve aucun cache de paquets entre messages.

## Différences sémantiques

- Les objets de stock utilisent désormais une description imbriquée. UID, référence catalogue et quantité ont des chemins séparés.
- Les lignes HDV ont également changé l'ordre de ces identifiants. Les quatre positions des lots restent conservées, y compris les positions nulles.
- La confirmation d'achat expose un booléen exploité par le client. Aucun des deux entiers opaques n'est supposé être un UID : le suivi exige une offre connue avant l'achat, une seule requête non ambiguë, la même connexion et une addition d'inventaire unique.
- Le résultat d'atelier est partagé entre craft et FM. La présence explicite du statut de puits identifie la FM, même si ce statut vaut zéro.
- Le bouton FM « prêt » n'envoie plus de référence de rune. L'UID provient du slot précédemment confirmé et de sa description catalogue ; un décrément et un résultat correspondant restent requis pour comptabiliser une tentative.
- Les historiques HDV quotidien et mensuel sont reprojetés séparément ; la nouvelle série annuelle n'est pas injectée dans le contrat des 30 derniers jours.
- Un lot de plusieurs annonces à déposer n'est jamais arbitrairement réduit à sa première ligne par le suivi historique des annonces unitaires.

## Champs internes de provenance

Le champ 13 des effets normalisés du profil copie leur identifiant d'effet. Il empêche un variant non interprété de devenir artificiellement un entier zéro dans le lecteur FM historique. Les champs 14 à 21 conservent les variants non utilisés sous forme opaque. Les effets entiers et dés sont convertis vers les contrats déjà consommés par les statistiques, familiers, montures et âmes.

Le champ 13 d'un résultat d'atelier copie son résultat ; celui d'une description/slot copie son UID. Ces marqueurs sont internes, ne changent pas les replays historiques et ne représentent pas un nouveau champ métier du jeu.

Les empreintes des pouvoirs de familiers et des ventes excluent uniquement le marqueur d'effet valide. Elles conservent exactement les autres octets et leur ordre pour préserver les identifiants historiques existants. Un marqueur incohérent est rejeté ; aucun ancien format n'est supposé pour un variant opaque nouveau.

Les diagnostics conservent la clé et les octets physiques d'origine lorsque leur écriture est activée. Une erreur d'écriture du diagnostic ne doit pas bloquer l'attribution du serveur ni le traitement métier.

## Références de l'analyse locale

- `GameAssembly.dll` SHA-256 : `76CE9DF3AA273FB2066F86B08F542F2508A6F63CA31C29B7B994123145F67118`.
- `global-metadata.dat` SHA-256 : `CD7D5C5B5992EDE5A3EAFEF9A2ED63A0D196E7A4B6BF77116B56ACCE82F86D70`.
- Les fichiers du client et captures locales ne sont pas inclus dans le dépôt. Les tests de migration n'utilisent aucune identité réelle.
