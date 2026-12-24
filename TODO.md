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
- **Import: codifica delle proprietà su più thread.** (Da fare prima della scrittura diretta qui sotto.) In un import di 617.740 righe da ~60 valori con `CREATE (n:L) SET n = r`, conversione, codifica e scrittura in memoria delle proprietà sono la fase più lunga (~3,1 s su 8,4). Idea: molti thread codificano i blob di righe diverse, **un solo** thread alloca e scrive, in ordine di riga. Non una coppia codificatore / scrittore: la codifica va divisa tra tutti i core.
  - Vale solo se il valore dipende dalla sola riga in ingresso (niente letture dello store): da riconoscere nel planner, come `RowLocal` / `ReadsOnlyOther`.
  - I token delle chiavi nuove, gli indici, i vincoli unique e le statistiche restano allo scrittore; ordine, id ed errori devono coincidere con l'esecuzione sequenziale (la riesecuzione delle transazioni concorrenti li confronta).
  - Poche righe in volo per volta: 16 mila righe in coda hanno raddoppiato il tempo per colpa del GC (vedi `CLAUDE.md`, flussi in ingresso).
- **Import: pagine nuove scritte direttamente nei file, senza passare dal WAL.** Oggi i dati si scrivono due volte (693 MB di WAL, poi ~740 MB nei file): WAL e checkpoint costano ~2,3 s su 8,4, guadagno stimato 1–1,5 s e meno memoria nell'overlay. Sequenza: pagine nuove nei file → flush dei file → frame nel WAL con le sole pagine già esistenti (intestazione, record, indici), che rende valido il commit. Prima di quel frame le pagine sono oltre `DataPageHigh`, quindi ignorate. Vincoli:
  - il flush prima del frame serve **anche** in `SyncMode.Normal`: altrimenti dopo un blackout un commit valido può puntare a pagine mai scritte;
  - solo pagine prese da `DataPageHigh`, mai dalla lista libera: quelle riciclate possono essere lette da snapshot aperti, e i frame vecchi del WAL verrebbero riapplicati sopra;
  - una transazione annullata lascia dati sporchi oltre `DataPageHigh`, e i delta del WAL si calcolano sul contenuto precedente: chi riusa quelle pagine deve salvarle intere (o vanno azzerate in modo durevole);
  - i file crescono con i lettori attivi (oggi solo al checkpoint, in esclusiva): verificare `EnsurePages`;
  - costa un flush per commit: solo oltre una soglia di pagine nuove (qualche MB), il resto continua come oggi;
  - prima di iniziare servono test che simulino il blackout in ogni punto della sequenza.
- **Scritture.** Restano su un solo thread (scrittore esclusivo). Un'eventuale parallelizzazione riguarderebbe solo la parte di lettura che precede una barriera `Eager`, calcolata in parallelo e poi applicata in sequenza.

## Correttezza

- **Scritture che cambiano le righe ancora da leggere.** Per le label è risolto (`Planner.BeforeLabelWrite`); restano due casi senza barriera `Eager`:
  - proprietà senza indice: `MATCH (a:X {p: 1})-[:R]->(b) SET b.p = 1` può trovare anche i `b` appena modificati, se vengono letti dopo;
  - `CREATE` sotto più scan: con due nodi `:A`, `MATCH (a:A), (b:A) CREATE (:A)` crea 6 nodi invece di 4, perché lo scan interno riparte e vede quelli nuovi.
  - Una barriera sempre presente tiene in memoria tutte le righe: metterla solo quando serve, come per le label (l'unico nodo letto da uno scan che gira una volta sola è sicuro).

## Non da fare (già valutate)

- Async oltre alle attese delle scritture e delle sorgenti asincrone (già fatte: `ExecuteAsync`, `StreamAsync`, `BeginTransactionAsync`, `CommitAsync`): letture, `Cursor.Next`, operatori restano sincroni. Il lavoro è CPU-bound su file mappati, i page fault non sono "awaitabili" e una macchina a stati per riga rallenterebbe il percorso caldo (anche Microsoft.Data.Sqlite ha `*Async` solo di facciata).
- Neo4j embedded che non scala con i thread nel confronto: è un limite di Neo4j, non nostro.
- Multi-processo sullo stesso database: scelta voluta (vedi `CLAUDE.md`).
