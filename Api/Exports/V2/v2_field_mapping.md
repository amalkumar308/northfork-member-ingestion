# Quillon member export: v1 → v2 mapping (synthetic)

| v1 field | v2 field |
|---|---|
| mbr_id | member_id |
| first_name | given_name |
| last_name | family_name |
| sex | gender |
| birth_year | birth_year |
| preferred_language | language_pref (ISO code) |
| phone | contact.phone_primary |
| care_manager | assigned_cm |
| risk_tier | risk.tier |
| open_gaps | care_gaps (array) |
| last_contact_at / last_contact_outcome | last_outreach.at / last_outreach.outcome |
| outreach_opt_out | consent.outreach.status (`active` / `opted_out`) |
| enrollment_status | enrollment.status |
| (none) | record_updated_at |
| (none) | consent.outreach.updated_at |

Notes from Quillon:
- v2 uses cursor pagination (`next_cursor`). Null means it's the last page.
- v1 is turned off on 2026-12-17. During the overlap, a member may appear in both feeds.
- v1 rows do not carry an update timestamp.