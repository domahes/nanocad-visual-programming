using System.Collections.Generic;
using Graph.CadBridge;
using Teigha.DatabaseServices;

namespace Graph.NanoCad;

/// <summary>Stores parametric graph-to-DWG Handle bindings and audit log in NamedObjectsDictionary/NVP_BINDINGS_V1/STATE.</summary>
internal static class CadBindingStore
{
    private const string DictName = "NVP_BINDINGS_V1";
    private const string RecordName = "STATE";

    public static CadBindingStoreState ReadReadOnly(Database db)
    {
        using var tr = db.TransactionManager.StartOpenCloseTransaction();
        return ReadFromTransaction(db, tr);
    }

    public static CadBindingStoreState ReadFromTransaction(Database db, Transaction tr)
    {
        var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
        if (!nod.Contains(DictName)) return CadBindingStoreState.Empty();
        var dict = (DBDictionary)tr.GetObject(nod.GetAt(DictName), OpenMode.ForRead);
        if (!dict.Contains(RecordName)) return CadBindingStoreState.Empty();
        var xrec = (Xrecord)tr.GetObject(dict.GetAt(RecordName), OpenMode.ForRead);
        return ParseXrecord(xrec);
    }

    public static void WriteInTransaction(Database db, Transaction tr, CadBindingStoreState state)
    {
        var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
        DBDictionary dict;
        if (nod.Contains(DictName))
        {
            dict = (DBDictionary)tr.GetObject(nod.GetAt(DictName), OpenMode.ForWrite);
        }
        else
        {
            dict = new DBDictionary();
            nod.SetAt(DictName, dict);
            tr.AddNewlyCreatedDBObject(dict, true);
        }

        Xrecord xrec;
        if (dict.Contains(RecordName))
        {
            xrec = (Xrecord)tr.GetObject(dict.GetAt(RecordName), OpenMode.ForWrite);
        }
        else
        {
            xrec = new Xrecord();
            dict.SetAt(RecordName, xrec);
            tr.AddNewlyCreatedDBObject(xrec, true);
        }

        var buffer = new ResultBuffer();
        foreach (string chunk in state.ToChunks(200))
            buffer.Add(new TypedValue((int)DxfCode.Text, chunk));
        xrec.Data = buffer;
    }

    private static CadBindingStoreState ParseXrecord(Xrecord xrec)
    {
        var data = xrec.Data;
        if (data == null) return CadBindingStoreState.Empty();
        var chunks = new List<string>();
        foreach (var tv in data.AsArray())
        {
            if (tv.TypeCode == (int)DxfCode.Text && tv.Value is string s)
                chunks.Add(s);
        }
        return CadBindingStoreState.FromChunks(chunks);
    }
}
