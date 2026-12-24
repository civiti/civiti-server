# Civiti Server

Backend-ul platformei [Civiti](https://civiti.ro) — API REST pentru aplicația de participare civică.

## Ce face

API-ul gestionează toată logica de business a platformei Civiti:

- CRUD pentru probleme civice (issues)
- Campanii coordonate de email către autoritățile locale
- Moderare conținut via Google Perspective API
- Autentificare și autorizare cu Supabase Auth (JWT)
- Generare QR code și PDF-uri pentru partajarea problemelor
- Email-uri tranzacționale via Resend

## Tech Stack

- **Framework**: .NET 10 Minimal API, C#
- **Auth**: Supabase Auth (JWT validation, custom claims pentru roluri)
- **Database**: PostgreSQL (via Supabase)
- **Email**: Resend (template-uri în română)
- **Content Moderation**: Google Perspective API
- **Deployment**: Railway (dev + production)
- **Containerizare**: Docker

## Dezvoltare locală

```bash
dotnet restore
dotnet run --project Civiti.Api
```

Necesită un fișier `.env` — vezi `.env.example` pentru variabilele necesare.

## Deployment

Serverul este deploy-at pe **Railway** cu două medii: `dev` și `production`. Deploy-ul se face automat la push pe branch-ul corespunzător.

## Civiti MCP

Serverul [MCP](https://modelcontextprotocol.io) le permite asistenților AI, precum Claude, să citească date civice din Civiti și, cu acordul utilizatorului, să acționeze în contul acestuia.

- **Pentru cetățeni:** [ghidul de pe civiti.ro](https://civiti.ro/ghid) (în curs de publicare)
- **Pentru dezvoltatori:** [referința tehnică](Civiti.Mcp/README.md), cu endpoint-urile, autentificarea, lista de tool-uri și depanarea

## Căutarea adreselor

Sugestiile de adrese și sectorul unui punct (`/api/places`) vin din date incluse în server: © [OpenStreetMap contributors](https://www.openstreetmap.org/copyright) (ODbL) și ANCPI (CC BY 4.0). Cum funcționează și cum se refac datele: [docs/technical/places-search.md](docs/technical/places-search.md).

## Alte repo-uri

- [civiti-web](https://github.com/civiti/civiti-web) — Frontend (Angular 19)
- [civiti-mobile](https://github.com/civiti/civiti-mobile) — Aplicație mobilă (Expo / React Native)
