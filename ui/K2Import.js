Ext.define('CMDBuildUI.view.widgets.custom.K2Import.K2Import', {
    extend: 'Ext.panel.Panel',
    alias:'widget.k2-import',
    mixins:['CMDBuildUI.view.widgets.Mixin'],
    layout: 'fit',
    config: { target: null, widget: null, formMode: null },
    items: [{xtype:'component', autoEl:{tag:'iframe', title:'Кадровая выгрузка',
        style:'border:0;width:100%;height:100%'}}],
    listeners: {
        afterrender: function (view) {
            var frame = view.down('component').getEl().dom;
            function receive(event) {
                if (event.origin !== location.origin || event.source !== frame.contentWindow || !event.data) return;
                var target = view.getTarget() || view.lookupViewModel().get('theTarget');
                if (!target || !target.getData) return;
                var mode = view.getFormMode() || view.lookupViewModel().get('formMode');
                if (event.data.action === 'k2-ready') {
                    var card = target.getData();
                    frame.contentWindow.postMessage({action:'k2-card',card:card,
                        className:card._type || target.get('_type'), id:target.phantom ? null : target.getId(),
                        readOnly:mode === 'read'}, location.origin);
                }
                if (event.data.action === 'k2-fill' && mode !== 'read') {
                    var fields = event.data.fields;
                    if (!fields || Object.keys(fields).some(function(k){return !/^[A-Za-z][A-Za-z0-9_]*$/.test(k)}))
                        return Ext.Msg.alert('Кадровая выгрузка','Недопустимое имя поля. Проверьте маппинг.');
                    try { target.set(fields); }
                    catch (err) { return Ext.Msg.alert('Кадровая выгрузка','Ошибка заполнения полей. Проверьте типы данных.'); }
                    view.fireEvent('popupclose');
                }
                if (event.data.action === 'k2-enrich' && mode !== 'read') {
                    var data = event.data;
                    var cls = target.get('_type'), id = String(data.cardId);
                    if (!/^[A-Za-z][A-Za-z0-9_]*$/.test(cls) || data.className !== cls ||
                        !/^[1-9][0-9]*$/.test(id) || !/^[a-f0-9]{32}$/.test(data.token)) return;
                    var same = !target.phantom && String(target.getId()) === id;
                    if (!same && !window.confirm('Перейти к карточке № ' + id + '? Несохранённые изменения текущей формы будут потеряны.')) return;
                    function fail(message) { Ext.Msg.alert('Кадровая выгрузка', Ext.String.htmlEncode(message)); }
                    function dirty(record) {
                        if (!record.dirty) return false;
                        fail('Карточка содержит несохранённые изменения. Сохраните или отмените их перед обогащением.');
                        return true;
                    }
                    if (same && dirty(target)) return;
                    function populate(record) {
                        if (dirty(record)) return;
                        var version = record.get('_beginDate');
                        var snapshot = JSON.stringify(record.getData());
                        fetch('/cmdbuild/k2cmdb/api/v1/import/enrichment/consume', {
                            method:'POST', headers:{'Content-Type':'application/json','X-K2':'1'},
                            body:JSON.stringify({token:data.token, className:cls, cardId:id, confirmRestore:data.confirmRestore})
                        }).then(function (r) {
                            return r.json().then(function (result) {
                                if (!r.ok) return fail(result.title || 'Повторите сравнение');
                                if (!record.destroyed && dirty(record)) return;
                                if (record.destroyed || version !== result.version || JSON.stringify(record.getData()) !== snapshot)
                                    return fail('Форма изменилась. Повторите сравнение.');
                                record.set(result.fields);
                            });
                        }).catch(function () { fail('Не удалось заполнить форму. Повторите сравнение.'); });
                    }
                    view.fireEvent('popupclose');
                    if (same) return populate(target);
                    var path = '#classes/' + cls + '/cards/' + id + '/edit';
                    location.hash = path;
                    var attempts = 0;
                    var timer = setInterval(function () {
                        var form = Ext.ComponentQuery.query('classes-cards-card-edit').find(function (panel) {
                            return panel.isVisible(true) && panel.lookupViewModel();
                        });
                        var record = form && form.lookupViewModel().get('theObject');
                        if (record && record.get('_type') === cls && String(record.getId()) === id && record.get('_beginDate')) {
                            clearInterval(timer);
                            if (location.hash === path) populate(record);
                            else fail('Проверьте открытое физлицо и повторите сравнение.');
                        } else if (++attempts > 150) {
                            clearInterval(timer);
                            fail('Не удалось открыть карточку для редактирования.');
                        }
                    }, 150);
                }
            }
            window.addEventListener('message', receive);
            view.on('destroy', function(){ window.removeEventListener('message',receive); });
            frame.src = '/cmdbuild/k2cmdb/';
        }
    }
});
