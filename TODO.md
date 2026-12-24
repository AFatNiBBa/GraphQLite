# TODO

Proposte di miglioramento emerse durante il lavoro e non ancora fatte. Prima di iniziarne una, chiedere conferma all'utente (alcune toccano l'API pubblica). Ogni modifica sul percorso caldo va misurata A/B (vedi `CLAUDE.md`).

## Prestazioni

- **Lettura diretta di `n.a.b`.** Per leggere un campo di una sottomappa salvata si ricostruisce tutta la mappa (`SpanReader.ReadValue`), nomi delle chiavi compresi, a ogni riga. Si potrebbero scorrere i byte e leggere solo il campo richiesto. Vale anche per `n.lista[0]`.
- **Forme condivise per le altre mappe.** I nodi e le relazioni restituiti condividono i nomi delle proprietà (`PropsShape`); `properties(n)`, `n {.*}`, le sottomappe e le mappe letterali (`{a: 1, b: n.x}`, la cui forma è nota già nel piano) creano ancora un `Dictionary` ciascuna. Richiede di cambiare il tipo interno delle mappe di `Value`.
- **Array delle label condivisi.** Ogni `Node` materializzato alloca il proprio array di label: si potrebbero internare per combinazione di label (stesso set → stessa istanza immutabile).
- **Parallelismo oltre il piano principale.** Oggi `GatherOp` / `SortOp` / `AggregateOp` parallelizzano solo sopra uno scan di nodi (`IPartitionedScan`) e `Planner.Parallelize` agisce solo sul piano principale delle query di sola lettura. Restano sequenziali:
  - scan di relazioni senza nodo di partenza (es. `MATCH ()-[r:T]->() RETURN ...`): servirebbe un `IPartitionedScan` sullo spazio degli id delle relazioni;
  - sottoquery `CALL { }` e rami interni non raggiungibili con `WithInput`;
  - `LIMIT` senza `ORDER BY` (lo scan sequenziale si ferma dopo poche righe: si potrebbe partire sequenziali e passare al gather solo oltre una soglia di righe consumate).
- **`SET` di una sola proprietà su nodi larghi.** Anche per una proprietà si decodificano e ricodificano tutte (stringhe comprese). Si potrebbero copiare i byte degli altri valori così come sono, o scrivere sul posto se il nuovo valore occupa gli stessi byte. Da misurare: con poche proprietà il guadagno è probabilmente nullo.
- **Spazio su disco delle proprietà.** Con 1M nodi da 60 proprietà il database occupa 2,0 GB, contro 0,8–0,95 GB di SQL Server, PostgreSQL e Neo4j. Le cause: i blob vanno in slot da potenze di due (`Blobs.ClassOf`: un blob appena sopra 1 KB ne occupa 2) e ogni entità ripete id delle chiavi e offset (8 byte a proprietà, 480 per nodo in questo caso). Possibili rimedi: classi intermedie (1,5 KB, 3 KB…), e forme salvate su disco una volta sola. Si scriverebbe anche meno durante gli import. Cambia il formato su disco.
- **Letture parallele nelle scritture senza barriera.** `MATCH (n:N) WHERE ... SET n.x = ...` che tocca una sola entità non ha `Eager`, quindi legge e scrive riga per riga su un thread. Con un filtro molto selettivo converrebbe aggiungere una barriera apposta per leggere in parallelo, ma se le righe sono tante finiscono tutte in memoria: servirebbe una stima della selettività, o un limite oltre il quale tornare sequenziali.

## Non da fare (già valutate)

- Async oltre alle attese delle scritture e delle sorgenti asincrone (già fatte: `ExecuteAsync`, `StreamAsync`, `BeginTransactionAsync`, `CommitAsync`): letture, `Cursor.Next`, operatori restano sincroni. Il lavoro è CPU-bound su file mappati, i page fault non sono "awaitabili" e una macchina a stati per riga rallenterebbe il percorso caldo (anche Microsoft.Data.Sqlite ha `*Async` solo di facciata).
- Neo4j embedded che non scala con i thread nel confronto: è un limite di Neo4j, non nostro.
- Multi-processo sullo stesso database: scelta voluta (vedi `CLAUDE.md`).
