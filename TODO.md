# TODO

Proposte di miglioramento emerse durante il lavoro e non ancora fatte. Prima di iniziarne una, chiedere conferma all'utente (alcune toccano l'API pubblica). Ogni modifica sul percorso caldo va misurata A/B (vedi `CLAUDE.md`).

## Prestazioni

- **Più campi della stessa sottomappa in una passata.** `n.m.a, n.m.b, …` scorre la mappa una volta per campo (`NestedPath`). È molto meglio che costruirla ogni volta, ma se i campi letti sono tanti (circa metà di una mappa da 30, tutti in una da 10) conviene `WITH n.m AS m`, che la costruisce una volta sola. Il planner potrebbe raccogliere i percorsi con la stessa radice e leggerli insieme; attenzione alla valutazione pigra (`CASE`, `AND`) e alle scritture in mezzo.
- **Forme condivise per le altre mappe.** I nodi e le relazioni restituiti condividono i nomi delle proprietà (`PropsShape`); `properties(n)`, `n {.*}`, le sottomappe e le mappe letterali (`{a: 1, b: n.x}`, la cui forma è nota già nel piano) creano ancora un `Dictionary` ciascuna. Richiede di cambiare il tipo interno delle mappe di `Value`.
- **Array delle label condivisi.** Ogni `Node` materializzato alloca il proprio array di label: si potrebbero internare per combinazione di label (stesso set → stessa istanza immutabile).
- **Parallelismo oltre il piano principale.** Oggi `GatherOp` / `SortOp` / `AggregateOp` parallelizzano solo sopra uno scan di nodi (`IPartitionedScan`) e `Planner.Parallelize` agisce solo sul piano principale delle query di sola lettura. Restano sequenziali:
  - scan di relazioni senza nodo di partenza (es. `MATCH ()-[r:T]->() RETURN ...`): servirebbe un `IPartitionedScan` sullo spazio degli id delle relazioni;
  - sottoquery `CALL { }` e rami interni non raggiungibili con `WithInput`;
  - `LIMIT` senza `ORDER BY` (lo scan sequenziale si ferma dopo poche righe: si potrebbe partire sequenziali e passare al gather solo oltre una soglia di righe consumate).
- **`SET` di una sola proprietà su nodi larghi.** Anche per una proprietà si decodificano e ricodificano tutte (stringhe comprese). Si potrebbero copiare i byte degli altri valori così come sono, o scrivere sul posto se il nuovo valore occupa gli stessi byte. Da misurare: con poche proprietà il guadagno è probabilmente nullo.
- **Letture parallele nelle scritture senza barriera.** `MATCH (n:N) WHERE ... SET n.x = ...` che tocca una sola entità non ha `Eager`, quindi legge e scrive riga per riga su un thread. Con un filtro molto selettivo converrebbe aggiungere una barriera apposta per leggere in parallelo, ma se le righe sono tante finiscono tutte in memoria: servirebbe una stima della selettività, o un limite oltre il quale tornare sequenziali.

## Non da fare (già valutate)

- Async oltre alle attese delle scritture e delle sorgenti asincrone (già fatte: `ExecuteAsync`, `StreamAsync`, `BeginTransactionAsync`, `CommitAsync`): letture, `Cursor.Next`, operatori restano sincroni. Il lavoro è CPU-bound su file mappati, i page fault non sono "awaitabili" e una macchina a stati per riga rallenterebbe il percorso caldo (anche Microsoft.Data.Sqlite ha `*Async` solo di facciata).
- Neo4j embedded che non scala con i thread nel confronto: è un limite di Neo4j, non nostro.
- Multi-processo sullo stesso database: scelta voluta (vedi `CLAUDE.md`).
