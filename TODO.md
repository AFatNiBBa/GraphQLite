# TODO

Proposte di miglioramento emerse durante il lavoro e non ancora fatte. Prima di iniziarne una, chiedere conferma all'utente (alcune toccano l'API pubblica). Ogni modifica sul percorso caldo va misurata A/B (vedi `CLAUDE.md`).

## Prestazioni

- **Forme condivise per le altre mappe.** I nodi e le relazioni restituiti condividono i nomi delle proprietà (`PropsShape`); `properties(n)`, `n {.*}`, le sottomappe e le mappe letterali (`{a: 1, b: n.x}`, la cui forma è nota già nel piano) creano ancora un `Dictionary` ciascuna. Richiede di cambiare il tipo interno delle mappe di `Value`.
- **Parallelismo oltre il piano principale.** Oggi `GatherOp` / `SortOp` / `AggregateOp` parallelizzano solo sopra uno scan di nodi (`IPartitionedScan`) e `Planner.Parallelize` agisce solo sul piano principale delle query di sola lettura. Restano sequenziali:
  - scan di relazioni senza nodo di partenza (es. `MATCH ()-[r:T]->() RETURN ...`): servirebbe un `IPartitionedScan` sullo spazio degli id delle relazioni;
  - sottoquery `CALL { }` e rami interni non raggiungibili con `WithInput`;
  - `LIMIT` senza `ORDER BY` (lo scan sequenziale si ferma dopo poche righe: si potrebbe partire sequenziali e passare al gather solo oltre una soglia di righe consumate).
- **Import da più sorgenti in parallelo.** Più flussi letti e convertiti insieme, con un solo thread che scrive. Richiede un'aggiunta all'API. Prototipo: 1,6 s con 4 sorgenti, 2,0 s con 8 (GC); `ReadAhead()` con una sola sorgente fa 1,8 s, quindi conviene solo se è la lettura della sorgente a essere lenta.
- **Letture parallele nelle scritture senza barriera.** `MATCH (n:N) WHERE ... SET n.x = ...` che tocca una sola entità non ha `Eager`, quindi legge e scrive riga per riga su un thread. Con un filtro molto selettivo converrebbe aggiungere una barriera apposta per leggere in parallelo, ma se le righe sono tante finiscono tutte in memoria: servirebbe una stima della selettività, o un limite oltre il quale tornare sequenziali.

## Funzionalità

- **PITR (tornare a un momento preciso).** Richiesta dell'utente, per il futuro. Oggi il `wal` serve solo al recupero dopo un crash e si svuota a ogni checkpoint. Servono:
  - ~~una copia di base fatta a database aperto~~: fatta (`db.Backup`); deve però salvare il numero dell'ultimo commit che contiene, per sapere da dove riprendere i frame;
  - l'archivio dei frame del WAL prima che il checkpoint li elimini, con la data di ogni commit (oggi il frame ha solo il numero di sequenza);
  - le pagine delle scritture dirette (commit grandi), che non passano dal WAL: vanno archiviate a parte, oppure con l'archivio attivo si rinuncia alla scrittura diretta;
  - il ripristino: copia di base più i frame fino al momento scelto. Con l'archivio spento non deve costare nulla.

- **Compilazione e test automatici su GitHub** per Windows, Linux e macOS, a ogni push. Finora motore e pacchetto Node sono stati provati solo su Windows, e la scrittura su disco dipende dal sistema. Indispensabile per il pacchetto Node, che va compilato su ogni sistema.
- **Pacchetto Node: da prototipo a pubblicabile.** `bindings/node` funziona su Windows x64. Mancano: compilazione e prova su Linux e macOS (anche ARM), pubblicazione su npm con una DLL per sistema, valori temporali con fuso orario e precisione completa, annullamento di una query (`AbortSignal`), opzioni del database, un metodo per importare da un iterabile a blocchi.

## Non da fare (già valutate)

- Async oltre alle attese delle scritture e delle sorgenti asincrone (già fatte: `ExecuteAsync`, `StreamAsync`, `BeginTransactionAsync`, `CommitAsync`): letture, `Cursor.Next`, operatori restano sincroni. Il lavoro è CPU-bound su file mappati, i page fault non sono "awaitabili" e una macchina a stati per riga rallenterebbe il percorso caldo (anche Microsoft.Data.Sqlite ha `*Async` solo di facciata).
- Libreria precompilata (ReadyToRun) per velocizzare il primo import: misurata, non cambia nulla (1M righe in memoria: 2,36 s contro 2,40 s), perché il codice caldo viene comunque ricompilato dal JIT. Aiuta solo le prime query piccole di un processo (60 → 22 ms in tutto) e triplica le DLL (0,5 → 1,6 MB): attiva per la shell, non per la libreria. Sul primo import rende di più `TieredPGO=0` nell'applicazione (2,36 → 2,04 s).
- Neo4j embedded che non scala con i thread nel confronto: è un limite di Neo4j, non nostro.
- Multi-processo sullo stesso database: scelta voluta (vedi `CLAUDE.md`).
