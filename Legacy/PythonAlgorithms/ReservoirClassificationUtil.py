"""储层分类算法。

用途：根据储层特征识别储层类别。
类型：储层表征 / 多分类。
核心模型：GradientBoostingClassifier。
输出：储层分类结果和 accuracy 指标。
"""

import os
import uuid

import joblib
from sklearn.model_selection import train_test_split, GridSearchCV
from sklearn.ensemble import GradientBoostingClassifier
from sklearn.preprocessing import StandardScaler

from sklearn.metrics import (
    accuracy_score, classification_report
)

import pandas as pd
from .support import KldException, ModelService, get_config, kld

class ReservoirClassification(object):
    def __init__(self,user_id):
        self.user_id = user_id
        self.x_scaler_suffix='_x_scaler'
        self.y_scaler_suffix='_y_scaler'
        self.test_size=0.2
        self.random_state=42
        self.param_grid = {
            'n_estimators': [50, 100, 200],
            'learning_rate': [0.01, 0.1, 0.2],
            'max_depth': [3, 5, 7]
        }

    def train(self, model_entity, model_logging_info_entities, train_list, validation_list):
        self.model_name = f'{self.user_id}_RC_{uuid.uuid4()}'
        self.x_scaler_name = f'{self.model_name}{self.x_scaler_suffix}'
        self.y_scaler_name = f'{self.model_name}{self.y_scaler_suffix}'

        x=train_list.iloc[:,1:-1]
        y=train_list.iloc[:,-1]

        #  缺失值处理（按列均值填充，避免标准化报错）
        x = x.fillna(x.mean(numeric_only=True))

        #  切分
        x_train_raw, x_test_raw, y_train, y_test = train_test_split(
            x, y, test_size=self.test_size, random_state=self.random_state, stratify=y
        )

        #  标准化（只用训练集fit，避免数据泄漏）
        scaler = StandardScaler()
        x_train = scaler.fit_transform(x_train_raw)
        x_test = scaler.transform(x_test_raw)

        #  网格搜索 + 训练
        gbdt = GradientBoostingClassifier(random_state=self.random_state)
        grid_search = GridSearchCV(
            estimator=gbdt,
            param_grid=self.param_grid,
            cv=5,
            scoring='accuracy',
            n_jobs=-1,
            verbose=1
        )
        grid_search.fit(x_train, y_train)

        print("最佳参数:", grid_search.best_params_)
        print("最佳CV准确率:", grid_search.best_score_)

        best_model = grid_search.best_estimator_
        best_model.fit(x_train, y_train)

        #  训练集评估（accuracy + report）
        y_train_pred = best_model.predict(x_train)
        train_acc = accuracy_score(y_train, y_train_pred)
        print(f"\n训练集 Accuracy: {train_acc:.4f}")
        print("\n训练集分类报告:\n", classification_report(y_train, y_train_pred, digits=4))

        #  测试集评估（accuracy + report）
        y_test_pred = best_model.predict(x_test)
        test_acc = accuracy_score(y_test, y_test_pred)
        print(f"\n测试集 Accuracy: {test_acc:.4f}")
        print("\n测试集分类报告:\n", classification_report(y_test, y_test_pred, digits=4))

        #  输出【测试集】CSV：原始特征 + 真实标签 + 预测标签 + 是否正确 + 概率(若支持)
        test_out = x_test_raw.copy()
        test_out["真实标签"] = y_test.values
        test_out["预测标签"] = y_test_pred
        test_out["是否正确"] = (test_out["真实标签"] == test_out["预测标签"]).astype(int)

        cfg=get_config()

        model_path=f'{cfg.model.path}/{self.x_scaler_name}'
        os.makedirs(os.path.dirname(model_path), exist_ok=True)
        joblib.dump(scaler, model_path)

        joblib.dump(best_model,f'{cfg.model.path}/{self.model_name}.joblib')

        model_entity.model_code=self.model_name
        model_entity.evaluation_metric="accuracy"
        model_entity.score=test_acc
        ModelService.create(model_entity, model_logging_info_entities)

        # joblib.dump({
        #     "selected_features": selected_features,
        #     "label_col": LABEL_COL,
        #     "best_params": grid_search.best_params_
        # }, meta_path)
        #
        # print("已保存模型:", model_path)
        # print("已保存Scaler:", scaler_path)
        # print("已保存Meta:", meta_path)
        # await sse_manager.send_to_user(user_id, model_result, self.model_entity.model_code)

        return model_entity.id,test_acc
    def predict(self, id,df):
        model_entity = ModelService.query_by_id(id)

        if model_entity is None:
            e = KldException("模型对象不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
            raise e
        model_id = model_entity.model_code
        self.model_name= model_id
        self.x_scaler_name=f'{self.model_name}{self.x_scaler_suffix}'
        self.y_scaler_name=f'{self.model_name}{self.y_scaler_suffix}'

        cfg=get_config()

        model_path=os.path.join(cfg.model.path,f'{self.model_name}.joblib')
        if not os.path.exists(model_path):
            e=KldException("模型不存在，请确认模型id是否正确",kld.ErrorCode.ResourceNotFound)
            raise e
        x_scaler_id=f'{cfg.model.path}/{self.x_scaler_name}'
        if not os.path.exists(x_scaler_id):
            e = KldException("模型不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
            raise e

        # y_scaler_id=f'{config.get_model_path()}/{self.y_scaler_name}'
        # if not os.path.exists(y_scaler_id):
        #     e = KldException("模型不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
        #     raise e

        x_scaler_fit = joblib.load(x_scaler_id)
        # y_scaler_fit = joblib.load(y_scaler_id)
        model=joblib.load(model_path)
        x_dataset_data = x_scaler_fit.transform(df.iloc[:, 1:])

        y_pred = model.predict(x_dataset_data)
        # y_result=y_scaler_fit.inverse_transform(y_pred)
        df_result=pd.concat([df.iloc[:,0],pd.DataFrame(y_pred,columns=[model_entity.target_logging])],axis=1)

        return df_result


