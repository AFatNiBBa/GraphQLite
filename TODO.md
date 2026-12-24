# TODO

Proposte di miglioramento emerse durante il lavoro e non ancora fatte. Prima di iniziarne una, chiedere conferma all'utente (alcune toccano l'API pubblica). Ogni modifica sul percorso caldo va misurata A/B (vedi `CLAUDE.md`).

## Prestazioni

- **Mappa compatta delle proprietà di `Node` / `Relationship`.** `MATCH (n) RETURN n` con molti nodi è dominato da allocazioni e GC: circa 800 byte per nodo, soprattutto per il `Dictionary` delle proprietà. Con il gather parallelo il tempo migliore è sceso (84–200 → 33–70 ms per 200k nodi), ma la mediana no. Idea: due array paralleli (chiavi / valori), o un array di coppie, con ricerca lineare (le proprietà per nodo sono poche), esposti dietro un `IReadOnlyDictionary`. Tocca un tipo dell'API pubblica.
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
