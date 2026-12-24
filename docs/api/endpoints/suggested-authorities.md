# Suggested authorities

`GET /api/authorities/suggested` returns the authorities to offer for a problem in a sector of Bucharest,
in the order to show them. It is public, like `GET /api/authorities`, and uses no AI.

```
GET /api/authorities/suggested?district=Sector%203&problemType=illegalParking&category=transportation
```

| Parameter | Meaning |
| --- | --- |
| `district` | `Sector 1` to `Sector 6`. `sectorul 3` and `3` work too. Anything else gives only Primăria Municipiului București |
| `problemType` | A problem type, see [`draft-from-photos.md`](draft-from-photos.md) |
| `category` | An issue category. Used only when `problemType` is missing or unknown |

All are optional, and upper or lower case does not matter. An unknown value is ignored; it never gives an
error.

## Response 200

Between 0 and 5 authorities, with the fields of the normal list plus `preselected`:

```json
[
  {
    "preselected": true,
    "id": "a0000000-0000-0000-0000-000000003002",
    "name": "Poliția Locală S3",
    "email": "contact@example.com",
    "city": "București",
    "district": "Sector 3"
  }
]
```

`district` is `null` for an authority of the whole city. `preselected` says which ones to select for the
user from the start. The user can always change the selection.

## Rules

The rules are in `AuthoritySuggestionRules` (`Civiti.Infrastructure/Services`).

| Problem type | Suggested, in order (brackets: not preselected) |
| --- | --- |
| `illegalParking`, `abandonedVehicle` | Local police of the sector, city hall of the sector; Sector 3 also its parking directorate |
| `pothole`, `sidewalk` | City hall; Sector 5 also Administrația Dezvoltare Urbană, Sector 6 also ADP; (Administrația Străzilor București) |
| `waste` | City hall; Sectors 1, 3 and 5 also their sanitation unit |
| `greenSpace` | City hall; Sector 5 also Serviciul Spații Verzi, Sector 6 also ADP |
| `strayAnimals` | ASPA București; the animal units of Sectors 1 and 5; city hall |
| `illegalConstruction` | City hall; Sector 3 also Serviciul Disciplina în Construcții |
| `trafficSign` | City hall; Sector 3 also its traffic service |
| `lighting`, `waterSewer`, `other` | City hall |

Without a problem type, the city hall is the only preselected one. Units that fit the category are offered
without being selected, because a category is too wide to choose for the user.

**Authorities are matched by id.** The live database and a freshly seeded one (`StaticDataSeeder`) hold
the same authorities under different ids, so each entry in the table lists both. Names and e-mail
addresses are not used as keys because they get corrected over time. An authority that is missing or
inactive is skipped. When an authority is added, add its id to the table if it should be suggested.
